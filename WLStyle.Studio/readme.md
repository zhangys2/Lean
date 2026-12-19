# WLStyle Studio

Local, single-user research host for WLStyle strategies: a strategy workspace and runner, a
dedicated read-only Optimizer viewer and run history. It binds to loopback only and never loads a
strategy assembly into the host process.

## Pages and navigation

`/`, `/index.html`, `/?view=editor`, `/editor/`, `/editor/index.html`, `/backtest/` and
`/backtest/index.html` answer **302** redirects to `/workspace/`; legacy query strings are dropped.
The old root Results/Editor shell, standalone Editor entry and Backtest entry/assets are removed.
Workspace, Optimizer and History link to one another. `/optimizer/` is a thin host that mounts the
existing read-only `mountOptimizer` module with the shared login overlay; Optimizer logic and APIs
are unchanged. History remains a separate page.

Removing those pages does **not** remove their APIs. `/api/editor/files`, `/api/results`,
`/api/backtests`, the Workspace APIs, Optimizer APIs and History APIs remain available to the new
pages and existing API clients.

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

Existing `/api/backtests` clients may opt into chart capture with
`captureCharts: { enabled: true, symbols: [...], indicators: [...] }`. The catalog must verify the
selected strategy as a `WLStrategyBase` subclass. Studio accepts 1–8 unique uppercase engine-format
symbols and any unique subset of SMA, EMA, BB, RSI, MACD, and ATR. It writes `wl-charts=true`,
`wl-charts-symbols`, and (when selected) `wl-charts-indicators`; omitted capture leaves the existing
Lean parameters unchanged. Workspace runs instead use the effective-universe defaults documented
below. The removed Backtest form is not another way to start either request shape. All capture
remains subject to the engine's bounded artifact budgets.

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
**409** `rename-pending` while a rename record names the path;
**429** when a compile is already running. Same body cap, login and CSRF
protection as the existing endpoints. If the client disconnects during the
compile or before admission, the compile is cancelled and no run starts; after
the run is created a disconnect changes nothing. No failure before admission
creates a run folder.

`GET /api/workspace/runs?strategyId=<32 hex>` lists the runs of one strategy id,
newest first, each projected as `id`, `status`, timestamps, `resultId`,
`workspacePath`, `aggregateHash`, `fileHashes`, `settings` (the
`StrategySettingsData` shape, with `sizerAmount` parsed from the recorded
request) and `chartCapture`. `GET /api/workspace/source-state?path=` returns the
current scoped hashes — the selected file plus `shared/**`, with the same
per-file and aggregate hash algorithm a run manifest records — so a client can
compare the shown run against the current code; it answers **409**
`rename-pending`, **404** for a missing file and **400** for a bad path. Both
endpoints, like `GET /api/workspace/parameters` and `POST /api/workspace/runs`,
refuse **409** `rename-pending` while a rename record names the path.

Workspace runs default chart capture **on** for their own symbols when the
request omits `captureCharts`: the first eight engine-valid symbols of the
effective universe, deduplicated, and off when there are none; an explicit
`captureCharts` wins, and the manifest records what was requested.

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
through the source API. Studio never runs git and works without a repo. When the workspace is a git
repository, Studio creates no commits and leaves `HEAD` and refs untouched; initializing the repository
and committing its files are user operations.

## Parameters from source

`GET /api/workspace/parameters?path=` reads the strategy class declared in that
file — all its partial parts plus base classes found in the same compiled set
(the file plus `shared/**`) — from one in-memory Roslyn compilation
(`Microsoft.CodeAnalysis.CSharp`; analysis only: the compilation is never
emitted, loaded or run, and no strategy code executes). The compilation
references the .NET reference set plus the same run assembly references a
workspace run build uses — the assemblies beside the configured launcher, so
a **Release build of Lean must exist beside the launcher** for the analysis to
bind the engine base at all (without it the response carries a reason and no
editable rows) — with the nullable context, implicit usings and preprocessor
symbols of the net10.0 project `CompileService` generates, parsed with the
**Release** configuration symbols a workspace run build uses
(`WorkspaceBuildIdentity.Configuration`), not the editor's own configuration,
so a parameter inside `#if RELEASE` / `#if DEBUG` is listed exactly as the run
gate will see it (`TRACE`, `RELEASE`, `NET`, `NET10_0`, `NETCOREAPP` and the
`*_OR_GREATER` chains); the metadata references are cached. The language version is the
newest the installed Roslyn (4.8) can parse — **C# 12**; C# 13/14-only syntax
degrades to what still binds, never a wrong answer. It
returns `{ path, sourceHash, strategy, reason, parameters }`, each parameter
with `name`, `type`, `default`, `min`, `max`, `step`, `editable` and `reason`.
The real overload is `AddParameter<T>(name, defaultValue, minValue, maxValue,
step)`. The strategy is the one non-abstract, non-generic class declared in the
selected file whose type symbol's base chain really reaches
`QuantConnect.Algorithm.WLStyle.WLStrategyBase` — partial classes, namespaces,
usings, aliases and interfaces need no rules of their own, two parts of one
partial class in the same file are one strategy (symbols are compared, not
declarations), an abstract base beside it in the same file is fine, and a
class whose base cannot be resolved only matters when no class in the file is
proven to be the strategy. A call counts only when its symbol is the
engine's `AddParameter<T>` called on the current instance (bare, `this.`,
`base.`, `this?.`); a call on another object, or one that does not bind (wrong
argument types, missing arguments), is not listed. The type is the bound `T`
however it was spelled (`decimal`, `Decimal`, `System.Decimal`, an alias), and
the values are the compiler's constant values converted to `T`, so `10L` for
decimal and a `const` field work. A call is editable only when it always runs
during `Initialize`: directly in the body of an `Initialize` override in the
base chain, not inside a condition, loop, lambda, local function, `catch`,
query, a short-circuit right side (`&&`, `||`, `??`, `??=`, `?:`, `?.`), or
after a statement that can return early (a `throw` expression counts too);
everywhere else (constructors, helper methods, `Execute`) it is listed as
**set in code** and is not editable. Only the most derived `Initialize` runs:
a call in a base class `Initialize` is editable only when every override below
it calls `base.Initialize(...)` at a position that always runs by the same
rule, otherwise it is listed set in code. Rows the engine would reject are not
editable, with that reason — minimum above maximum, default outside its range,
step not above zero — and duplicates with a different type or bounds carry the
reason the engine refuses them with; this does not block a run in Studio. There
is one row per exact name: duplicate names collapse into a single not-editable
row, and names differing only by letter case are listed as separate rows, not
editable, with a reason — the engine treats them as distinct parameters, so
neither duplicates nor case-differing names ever block a run (the
case-collision error stays for built-in catalog metadata). A non-constant name
is not listed at all. When the source has compile errors, what still binds is
listed; when no strategy class is declared in the file, several strategies are
declared, a base chain contains an error type and no class is proven, parsing
found syntax errors and no strategy was found (the file could not be fully
analysed), or the reference set is missing, the response carries a clear
`reason` and no editable rows — never a guess from a same-named class and
never a 500. A workspace run derives the same parameters from the exact
compiled snapshot (not the live file) and validates `settings.parameters` with
the existing checks: unknown, non-editable or out-of-range values are **400**
with no run, and only supplied values are passed to Lean. Built-in strategies
are unchanged.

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
created. A settings file whose source does not exist is a **leftover**: New
(including the editor's New File action), Clone, Rename and Restore to that
path never inherit it — it is moved aside, without loss (bytes and id intact),
to a unique dot-name next to it that the settings API never reads. The one
exception: restoring the trash entry those settings belong to uses them, but
only when the entry records settings, its own settings file is already gone,
and the hash matches; otherwise the leftover is moved aside too.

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
  workspace file, renaming the strategy class to match the target file name and
  copying the settings under a new `id`. The rename is semantic: exactly the
  tokens whose symbol is the strategy class are renamed — the declaration, its
  constructors, its destructor and every reference, including `global::`-qualified
  and `nameof` references — and nothing else changes, so a member of another
  type, an object-initializer name, a pattern variable or a foreign dot
  reference keeps its meaning. The renamed text is then recompiled in memory
  with the same sources and references, and the clone is refused (**400**, with
  the reason) when the renamed compilation has errors the original did not have
  or any remaining identifier binds to a different symbol than before, apart
  from the class itself — compared through a compilation-independent symbol key
  that uses full names with namespace, method arity, parameter ref kinds and
  constructor parameter types, and normalizes only the renamed class itself.
  An unexpected analysis failure refuses the clone with a reason (**400**), never
  a 500; the strategies list shows `cloneable: false` with the same reason.
  Like the parameter scan, the clone analysis binds against the assemblies
  beside the configured launcher, so it needs a **Release build of Lean beside
  the launcher** and parses at most **C# 12** (the installed Roslyn 4.8).
  `{ path, builtIn }` clones a catalog built-in from its
  source in `Algorithm.CSharp/WLStyle` of the configured Lean checkout, matched
  by parsed type name — never by a client-supplied path — with the same rename
  routine. A built-in whose source file declares several runnable strategies is
  refused (**400**), because the single-file copy could never run; one with no
  source file there is a **404**. A strategy whose partial parts span several
  files is refused rather than copied broken. The strategies list computes
  `cloneable` with the same routine (a probe rename), cached per file content
  hash so the list stays fast; a particular target name can still be refused
  (for example when it collides with an identifier already used in the source).
- `POST /api/workspace/strategies/rename` `{ path, newPath, sourceHash }` moves
  the source and its settings file and keeps the `id`; the class name stays and
  past runs are untouched. Everything is checked before anything moves: no
  compile running, the source exists and matches the hash (a missing source is
  a **404**), the target differs from the source (same path: **400**, nothing
  touched), and the target source is absent. Then a recovery record is written
  and synced at `.studio/rename.json` (from, to, source hash, settings hash or
  null) **before the first move**; the leftover settings at the target are
  moved aside, the source moves, the settings move, the directories of the move
  are synced — each target directory and its ancestors up to the workspace
  root, deduplicated, skipping directories that do not exist — and a sync that
  reports failure throws, so the record is kept rather than deleted; only then
  is the record deleted — in the success path, in the undo path of a plain
  failure, and in the finish of an interrupted rename alike. While the source
  and the settings are both still at the old path, any settings file at the
  new path is a leftover — even with equal bytes — and is moved aside instead
  of breaking the record. Every operation that takes the workspace lock — list,
  read, write, snapshot, settings read and write, run id, create, clone,
  rename, delete, trash, restore — first finishes a pending record, completing
  only the steps whose file is still at the old path with the recorded hash
  and whose target is free, so no run or save can slip between the two moves
  and fork the id. If finishing fails (an I/O error or a link) the record
  stays — `FinishPending` reports it as pending whenever the record file is
  still on disk after the failed finish or set-aside, even when it can no
  longer be read — and operations that name the record's old or new path are
  then refused
  with **409** `rename-pending` (read, write, settings, parameters, runs,
  create, clone, rename,
  delete, restore), the run id returns null for those paths so no new settings
  file or id appears at either path, and other paths, listing and snapshots
  continue to work. While the record is unreadable the refusal covers any
  path, not only the two recorded ones. If the state does not match the record, nothing is changed,
  the record is moved to a unique dot-name and the mismatch is reported in the
  log — a broken record never blocks the workspace. A move that fails without
  a crash is undone in the same call where possible; otherwise the record is
  left for the next operation. Equal bytes never prove that two files are the
  same strategy.
- `POST /api/workspace/strategies/delete` `{ path, sourceHash }` moves source
  and settings to `.studio/trash/<timestamp>-<random>/` with the original path
  and content hashes recorded in `origin.json` (written before any move).
  Nothing is deleted permanently. `GET /api/workspace/trash` lists entries;
  `POST /api/workspace/trash/restore` `{ id, path? }` checks both targets and
  compares hashes before moving either file, so a refusal leaves the trash
  entry complete. While the entry's own source is still in the entry, **any**
  file at the target is a **409** — even with equal bytes; only an entry whose
  own source is already gone may accept an identical file at the target.
  Target settings are a leftover whenever the target source is absent (also
  when the entry had no settings): they are used only when the entry records
  settings, its own settings file is gone and the hash matches, and are
  otherwise moved aside without loss. The entry is removed only when everything
  is restored. Past runs are kept.
- `POST /api/workspace/strategies/restore-run` `{ runId, path }` writes that
  run's selected source — verified against its recorded hash — as a new file.
  `shared/**` is not changed; the response lists the shared files that now
  differ from the run's.

Rename and delete require the source hash (**409** `source-changed` semantics on
mismatch) and are refused with **409** `compile-busy` while a compile of the
workspace is running; independently, the compile's post-build aggregate re-check
discards any build whose sources moved mid-build, so no stale build can be
admitted even if a move races a compile.

## Workspace page

`/workspace/` is the strategy workspace page: a strategy tree (name filter,
New/Clone/Rename/Delete, trash with restore, read-only built-ins that open with
a Clone action), a top bar with the run dropdown, View source, Restore as new
copy, Save, Clone, Run and Cancel, and four tabs — Settings (Data, Position
Sizing, Costs, Parameters; parameters the source sets in code are read-only
with the reason, and server field errors appear beside their fields), Code (the
shared editor with its file sidebar hidden), Results (Metrics, Equity &
Drawdown, Positions with a symbol filter, Monthly/Annual, By Symbol with a
totals row whose rows filter Positions, and Distributions with an SVG
histogram — loss bins hatched, counts on the bars, the side written as text
under each bar, a zero edge, and the same numbers as a table) and Chart (the
captured per-symbol chart with first/prev/next/last trade navigation). A bottom
bar on every tab shows the shown run's status, net profit, max drawdown, Sharpe
and trade count, or "not available" with the reason.

The open strategy, tab, shown run and result sub-tab live in the URL
(`?strategy=&tab=&run=&sub=`). Unsaved code is tracked per file in the editor's
models and mirrored into a store keyed by strategy path, so switching strategies
keeps every draft and the tree marks the strategies that carry one; Save and Run
save every dirty file of the compile set (the selected file plus `shared/**`)
first, so a run compiles exactly the code shown, and a save conflict keeps the
edits and refuses the run. The **Outdated** badge compares the shown run's
recorded source and settings against the current ones — code per file matched by
role (a rename alone is not outdated; dirty files compare by their editor text,
clean files by hash) and settings field by field (symbols as a normalized set,
numbers as numbers), unsaved edits included. Late answers never paint: every
load checks the result and session generations before touching the DOM.

One deliberate deviation from a pre-run capability display: an opt-in setting
the strategy does not support (symbols, sizer) is not disabled in the form
before the run — that would need capability analysis beyond this change's
server work — but is refused by the run gate, which reads the capabilities from
the compiled bytes, with a **400** field error shown beside the field.

## Tests

The real-engine integration tests are **not hermetic**: they need the checkout's **Release** artifacts
(`Launcher/bin/Release/QuantConnect.Lean.Launcher.dll`, `QuantConnect.Algorithm.CSharp.dll` and its
pdb) and the local market `Data/` tree. Build the solution in Release and keep the data folder in
place before running the Studio suite.