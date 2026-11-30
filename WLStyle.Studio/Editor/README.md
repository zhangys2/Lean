# Editor workspace and compile service

The Studio host owns the configured strategy workspace and exposes the editor API
behind its login/CSRF middleware. Generated build projects live in the configured
`Studio:Editor:BuildRoot`, or in `.studio-editor-build` beside the workspace.

## HTTP API

| Method | Path | Body | Response |
|---|---|---|---|
| GET | `/api/editor/files` | – | `{ "files": ["AlphaOne.cs", "sub/Beta.cs"] }` |
| GET | `/api/editor/files/{path}` | – | `{ "path", "text", "sourceHash" }` |
| PUT | `/api/editor/files/{path}` | `{ "text", "baseSourceHash" }` | same shape as GET; **409** on hash mismatch |
| POST | `/api/editor/compile` | `{ "sourceHash": "<optional sha256 hex>" }` | `{ "sourceHash", "success", "durationMs", "diagnostics" }` |

Paths are relative, URL-encoded and may contain `/`. Only `.cs` files are
visible. Traversal, absolute paths, links/reparse points, dangling links and
out-of-root components are rejected. File reads and writes revalidate every
path component before filesystem access. The non-Linux filesystem fallback is
best effort; race protection is Linux only. The workspace defaults to at most 200
files, 1 MiB per file and 8 MiB total. PUT JSON bodies are independently capped
at 6,300,000 bytes before deserialization. Saves use a flushed same-directory
temporary file followed by an atomic rename.

Hashes are lowercase SHA-256 of exact on-disk bytes. Text is presented with LF
newlines; save preserves the existing encoding, BOM and newline style.

## Compile boundary

- A snapshot is copied into a generated project. Compile refuses a build root
  beneath any ancestor containing `Directory.Build.*` or
  `Directory.Packages.props`. Generated projects also disable those imports, and
  restore uses a per-build NuGet configuration with all package sources cleared,
  a local scratch package cache and vulnerability auditing disabled.
- The child environment is cleared and rebuilt with only `PATH`, scratch `HOME`,
  scratch `DOTNET_CLI_HOME`, `DOTNET_NOLOGO` and
  `DOTNET_CLI_TELEMETRY_OPTOUT`.
- A single compile runs per Studio service instance. Concurrent compile requests
  receive 429. Stale scratch directories older than 24 hours are removed.
- On Linux the child starts in a new process group; timeout/cancellation kills
  that group and uses bounded waits. Captured stdout/stderr are synchronized and
  capped by UTF-8 bytes, including line separators.
- The compile process runs as the Studio operating-system user. This boundary
  does not provide an OS sandbox; untrusted source compilation retains that
  user's filesystem permissions. No compiled assembly is loaded or executed by
  Studio.

Routine tests use fake `dotnet` scripts. The ancestor-import sentinel test
verifies that compilation is refused when a parent contains synthetic MSBuild
files. The opt-in real-build test uses the configured SDK directly and must run
inside the repository's prescribed `flock`/systemd test wrapper.

## Licences

No third-party libraries. System.* / Microsoft.AspNetCore.* are part of the
.NET 10 SDK (MIT licence). Tests use NUnit 4.2.2 (MIT), NUnit3TestAdapter 4.6.0
(MIT) and Microsoft.NET.Test.Sdk 16.9.4 (MIT), already available in the local
NuGet cache.
