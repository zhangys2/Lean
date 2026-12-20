# Editor workspace and compile service

The Studio host owns the configured strategy workspace and exposes the editor API
behind its login/CSRF middleware. Generated build projects live in the configured
`Studio:Editor:BuildRoot`, or in `.studio-editor-build` beside the workspace.
The editor keeps one in-memory model and saved base hash per file, marks drafts
with `*`, and refuses to compile while any loaded file is dirty. A successful save
clears that file's marker; switching files and refreshing do not discard drafts.
The New File action creates an empty `.cs` file through PUT with an empty base hash.
A conflict reload explicitly replaces the active buffer and its base hash with the
server version; ordinary file switches preserve unsaved edits.

## Host page and navigation

The standalone `/editor/` page is removed. `/editor/` and `/editor/index.html` answer **302**
redirects to `/workspace/`, which hosts this shared editor module in its Code tab. Workspace,
Optimizer and History link to one another; `/optimizer/` is a dedicated host for the unchanged
read-only Optimizer module. The editor JavaScript, styles and every API below are retained.
A workspace may be a git repository: dot-directories are excluded as described below, and Studio
never creates commits or changes `HEAD` or refs.

## HTTP API

| Method | Path | Body | Response |
|---|---|---|---|
| GET | `/api/editor/files` | – | `{ "files": ["AlphaOne.cs", "sub/Beta.cs"] }`; client errors are JSON 400s |
| GET | `/api/editor/files/{path}` | – | `{ "path", "text", "sourceHash" }` |
| PUT | `/api/editor/files/{path}` | `{ "text", "baseSourceHash" }` | same shape as GET; **409** on hash mismatch |
| POST | `/api/editor/compile` | `{ "sourceHash": "<optional sha256 hex>", "path": "<optional file>" }` | `{ "sourceHash", "success", "durationMs", "diagnostics" }` |

With no `path`, the compile snapshots the whole workspace and `sourceHash` is the
workspace aggregate hash, exactly as before. With `path`, the compile is scoped:
it snapshots only that file plus every file under `shared/` (`shared/**/*.cs`),
and `sourceHash` is the selected file's own hash from the editor API. An
unrelated broken file cannot block a scoped compile; a broken `shared/` file
can. A hash mismatch, or any compiled file changing during the build, returns
the usual stale result (`STUDIO001`) and builds nothing.

Mutating editor requests use same-origin credentials and send the `studio-csrf`
cookie value in `X-CSRF-Token`. Save requires non-null `text`; an empty string is
valid. Paths are relative, URL-encoded and may contain `/`. Only `.cs` files are
visible. Traversal, absolute paths, links/reparse points, dangling links and
out-of-root components are rejected, and so is any path segment starting with
`.` (`.studio`, `.git`): dot-directories are skipped without descending when
listing, snapshotting or compiling, and dot-files are skipped like them, so a
workspace that is a git repo never hits the traversal-entry limit, a stray
`._Foo.cs` breaks nothing, and Studio's own files never count as sources.
File reads and writes revalidate every path component before filesystem access. The non-Linux filesystem fallback is
best effort; race protection is Linux only. The workspace defaults to at most 200
files, 1 MiB per file and 8 MiB total. PUT JSON bodies are independently capped
at 6,300,000 bytes before deserialization. Saves use a flushed same-directory
temporary file followed by an atomic rename. Existing-file saves enforce the
per-file limit; same-size and shrinking saves are not rejected by the aggregate
limit, even when the workspace is already over 8 MiB. Growth is measured from
file sizes and rejected when the projected total would exceed 8 MiB. New-file
saves and snapshots enforce the aggregate limit. Listings remain available when
only the aggregate is exceeded, with traversal, file-count and per-file limits
unchanged; a single file up to 1 MiB can be read and shrunk. A file already over
the 1 MiB per-file limit cannot be read or shrunk through Studio and must be
reduced externally. There is no delete API; remove offending files outside
Studio if a tree exceeds its traversal or file-count budget.

Hashes are lowercase SHA-256 of exact on-disk bytes. Text is presented with LF
newlines. Saves preserve encoding and BOM. The detected newline sequence is used
uniformly on output; mixed line endings normalize to the first detected CRLF, or
to CR when there is no CRLF but at least one CR, otherwise LF. Legacy Latin-1
files reject edits containing characters outside that encoding instead of
silently replacing them. Malformed UTF-8/UTF-16 BOM files may be displayed with
replacement characters, but saves are rejected and leave the original bytes intact.

## Compile boundary

- A snapshot is copied into a generated project. Only the configured build root
  itself is checked for `Directory.Build.*` and `Directory.Packages.props`; the
  generated project and command-line properties disable imports, so ancestor
  configuration cannot affect the build. A config file inside the build root
  refuses the build and reports its path.
- Strategy references are taken from the configured Lean checkout's
  `Algorithm.WLStyle`, `Algorithm.Framework`, `Algorithm`, `Common`, and
  `Indicators` `bin/<configuration>` outputs, matching the project references in
  `Algorithm.CSharp.csproj`. `Studio:Editor:Configuration` accepts `Debug` or
  `Release` and defaults to `Debug`, matching the normal `dotnet build` configuration.
  Missing references return one `STUDIO004` diagnostic containing the configuration
  and assembly filename before the child build starts. Build the five Lean projects
  in the selected configuration before compiling workspace strategies.
- Restore uses a per-build NuGet configuration with all package sources cleared,
  a local scratch package cache and vulnerability auditing disabled. The
  generated project has no package references and restore is offline.
- The child environment is cleared and rebuilt with `PATH`, scratch `HOME`,
  scratch `DOTNET_CLI_HOME`, `DOTNET_NOLOGO` and
  `DOTNET_CLI_TELEMETRY_OPTOUT`. On Windows only, `SystemRoot`, `WINDIR`,
  `TEMP`, `TMP`, `USERPROFILE` and `ComSpec` are copied from the parent.
- A single compile runs per Studio service instance. Concurrent compile requests
  receive 429. Stale scratch directories older than 24 hours are removed.
- A build meant for a run (`POST /api/workspace/runs`, see the Studio readme)
  uses the same sandboxed child, timeout, redaction and gate, but references the
  same five assemblies **beside the configured launcher** (the engine that will
  run it, not the editor's per-project `bin/<configuration>` outputs), compiles
  in `Release` under the fixed assembly name `WLStyle.Workspace.Strategy` (no
  Lean assembly uses that name) with a portable pdb, and returns the built DLL
  and pdb bytes to the caller together with the exact compiled sources and their
  hashes. The output directory is deleted after the bytes are read. The result
  also carries the type-to-declaring-file map read from the portable pdb (method
  sequence-point documents plus Roslyn's TypeDefinitionDocuments custom debug
  information), which the run admission uses to require the one runnable strategy
  to be declared in the selected file, and an explicit outcome: success,
  source-changed (the selected file or a compiled shared file changed before or
  during the build), failed, or cancelled (client disconnect — no run may start).
- On Linux the child starts in a new process group; timeout/cancellation kills
  that group and uses bounded waits. Captured stdout/stderr are synchronized and
  capped by UTF-8 bytes, including line separators. Diagnostic messages scrub
  build and reference directories; fallback diagnostics omit lines containing
  absolute paths.
- Known limit: Unquoted absolute paths with spaces in compile diagnostics are redacted only up to a slash-free word (for example, "Files" or "Visual" ends the match); quoted paths are fully redacted.
- The compile process runs as the Studio operating-system user. This boundary
  does not provide an OS sandbox; untrusted source compilation retains that
  user's filesystem permissions. No compiled assembly is loaded or executed by
  Studio.

Routine tests use fake `dotnet` scripts. The ancestor-import sentinel test
verifies that parent MSBuild files are ignored, while a build-root sentinel is
rejected with its path. The opt-in real-build test uses the configured SDK and
Lean references and must run inside the repository's prescribed locked test
wrapper. The host integration test compiles a small `QCAlgorithm` through the
real API without external network access; it uses the same `Debug`/`Release`
configuration as the Lean project outputs built by the test run.

## Workspace strategy, settings and parameter APIs

Beside the editor API, the host exposes the workspace strategy lifecycle under
`/api/workspace` (see the Studio readme for the full contract):
`GET /api/workspace/strategies` (workspace files plus read-only built-ins, each
with `cloneable` and a `reason` from the same code the clone uses, cached per
built-in file content hash so the list stays fast after the first call),
`POST .../create` (template; class name from the file name, refused when it is
a reserved or contextual keyword or `WLStrategyBase`), `POST .../clone`
(workspace file or catalog built-in; the class rename is semantic — exactly the
tokens whose symbol is the strategy class, verified by recompiling the renamed
text in memory with the same sources and references, refused when it would
introduce errors or change any other binding — compared through a symbol key
with full names, method arity, ref kinds and constructor parameter types that
normalizes only the renamed class; an unexpected analysis failure refuses with
a reason, never a 500 — and a built-in whose source file declares several
runnable strategies is refused because the copy could never run; a particular
target name can still be refused), `POST .../rename` and
`POST .../delete` (source hash required; rename checks everything before moving
anything, then writes and syncs a recovery record at `.studio/rename.json`
before the first move, moves the leftover aside, the source and the settings,
syncs the directories of the move — each target directory and its ancestors up
to the workspace root, deduplicated, skipping directories that do not exist —
and a sync that reports failure throws so the record is kept, and only then
deletes the record — in the success path, the undo path and
the finish alike; every lock-taking operation finishes a pending record first,
so an interrupted rename is completed by the next operation of any kind and no
run or save can fork the id between the moves; when finishing fails the record
stays — `FinishPending` reports it pending whenever the record file is still on
disk after the failed finish or set-aside, even unreadable, and then refuses
the two recorded paths, or any path while it cannot be read — and operations
naming its old or new path are refused **409**
`rename-pending` (read, write, settings, parameters, runs, create, clone,
rename, delete, restore; the run id returns null for those paths) while other
paths, listing and snapshots keep working; a
missing source is a 404), `POST .../restore-run` (a run's hash-verified source
as a new file),
`GET`/`PUT /api/workspace/settings` (per-strategy remembered settings at
`.studio/strategies/<path>.json`, revision-checked PUTs; the run id is not
created for a source that no longer exists, nor for a path named by a pending
rename record), `GET /api/workspace/runs?strategyId=` (the runs of one strategy
id, newest first, with their recorded hashes, settings and chart capture) and
`GET /api/workspace/source-state?path=` (the current scoped hashes — the
selected file plus `shared/**` — for the outdated comparison; both refuse
**409** `rename-pending`), and `GET /api/workspace/parameters`
(the bound `AddParameter` calls of the strategy class, read from one in-memory
Roslyn compilation against the run references — the assemblies beside the
configured launcher, so a **Release build of Lean beside the launcher** is
needed — parsed with the **Release** configuration symbols a workspace run
build uses (`WorkspaceBuildIdentity.Configuration`: `TRACE`, `RELEASE`,
`NET10_0`, the `*_OR_GREATER` chains), not the editor's own configuration, so
an `#if` block the real build
compiles is visible; the type is the bound `T`
however spelled, values are the compiler's constant values converted to `T`,
and a call is editable only when it always runs during an `Initialize`
override — only the most derived `Initialize` runs, so a base class call needs
every override below it to call `base.Initialize(...)` always — and rows the
engine would reject (minimum above maximum, default outside its range, step not
above zero, duplicates with different type or bounds) are not editable with
that reason; one row per exact name, with case-differing names listed
separately as not editable and never blocking a run; no strategy class in the
file, an unresolvable base chain with no proven strategy, several strategies,
syntax errors with no strategy found, or a missing reference set return a clear
`reason` with no editable rows). A settings file whose source does not exist is
a leftover: New
(including the editor's New File PUT), Clone, Rename and Restore to that path
move it aside, without loss, to a unique dot-name the settings API never reads,
instead of inheriting it. All of them hold the workspace lock, refuse links and
dot-segment paths, never overwrite an existing target (atomic no-replace
renames) and are refused while a compile is running. New files are created with
an atomic no-replace rename (`renameat2` with `RENAME_NOREPLACE` on Linux), so
two concurrent creates cannot both win.

## Licences

System.* / Microsoft.AspNetCore.* are part of the .NET 10 SDK (MIT licence).
Microsoft.CodeAnalysis.CSharp 4.8.0 (MIT licence, with Microsoft.CodeAnalysis.Common
4.8.0) is used for the semantic source analysis (parameters, class renaming):
one in-memory compilation per analysis, bound against the .NET reference set
plus the run assembly references, never emitted, loaded or run — no strategy
code is compiled to disk or executed by these readers. 4.8.0 is the version
already present in the local NuGet cache, so restore stays offline; its
newest parseable language version (`LanguageVersion.Preview`, **C# 12**) is
used because it predates the C# version the net10.0 SDK defaults to — C# 13/14
-only syntax degrades to what still binds, never a wrong answer. The analysis
parses with the preprocessor symbols of the **Release** configuration a
workspace run build uses (`WorkspaceBuildIdentity.Configuration`: `TRACE`,
`RELEASE`, `NET`, `NET10_0`, `NETCOREAPP`, the `*_OR_GREATER` chains), not the
editor's own configuration, and needs a **Release build of Lean
beside the configured launcher** to bind the engine base. Tests use NUnit 4.2.2
(MIT), NUnit3TestAdapter 4.6.0 (MIT) and Microsoft.NET.Test.Sdk 16.9.4 (MIT),
already available in the local NuGet cache.
