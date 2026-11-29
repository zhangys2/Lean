# P5-D1 editor workspace + compile service

Wired into the Studio host on `feature/wl-p5-d3-editor-wire`: the host references
this library, maps the endpoints behind A1's login/CSRF middleware, and uses
`Studio:Roots:StrategyWorkspace` as the app-managed strategy folder. Generated
build projects go to `Studio:Editor:BuildRoot` when configured, otherwise to a
`.studio-editor-build` sibling of the workspace (never inside it). The snippet
below records the wiring for reference.

Server side of P5-D. The host project and test project belong to P5-A1
(`feature/wl-p5-a-host`), so this is a standalone class library until that branch
lands. No UI files are owned here; another agent builds `wwwroot/editor/` against
the HTTP shapes below.

## HTTP API (fixed wire shapes)

| Method | Path | Body | Response |
|---|---|---|---|
| GET | `/api/editor/files` | – | `{ "files": ["AlphaOne.cs", "sub/Beta.cs"] }` (ordinal sorted, `/`-separated) |
| GET | `/api/editor/files/{path}` | – | `{ "path": "AlphaOne.cs", "text": "...", "sourceHash": "<sha256 hex>" }` |
| PUT | `/api/editor/files/{path}` | `{ "text": "...", "baseSourceHash": "<sha256 hex>" }` | same shape as GET; **409** `{ "error", "currentSourceHash" }` on hash mismatch |
| POST | `/api/editor/compile` | `{ "sourceHash": "<optional sha256 hex>" }` | `{ "sourceHash", "success", "durationMs", "diagnostics": [{ "file", "line", "column", "endLine", "endColumn", "severity", "code", "message" }] }` |

- `{path}` is URL-encoded and may contain `/` for subdirectories.
- `sourceHash` is lowercase SHA-256 hex of the exact bytes on disk. The aggregate
  workspace hash combines every allowlisted source path and byte hash; that is the
  value POST `/compile` returns and the value P5-B must carry into a run.
- Text is exposed with LF newlines. On save, the original encoding, BOM and
  newline style (LF / CRLF / CR) are detected from the bytes on disk and
  reapplied. Unknown bytes fall back to Latin-1 so they round-trip unchanged.
- Saves are atomic: write `<name>.<guid>.tmp` in the same directory, flush to
  disk, then `File.Move(..., overwrite: true)`. No temp file is left behind.
- GET of a missing file is 404; a path outside the root, an absolute path, a
  traversal segment or a symlink is 400; a non-`.cs` file is 400.

## Compile behaviour

- A snapshot of all allowlisted `.cs` files is copied to a generated project
  under the configured build root; the user cannot edit that project through the
  API. References are supplied from `CompileOptions.AssemblyReferences`.
- `dotnet build` is started with `ProcessStartInfo.ArgumentList` (never a shell
  string), `-c Release --nologo -v:q --maxcpucount:2`.
- Timeout kills and reaps the whole process tree (`Kill(entireProcessTree: true)`)
  and returns `success: false` with a `STUDIO002` diagnostic. Output capture is
  bounded (`CompileOptions.MaxOutputBytes`).
- If the requested hash does not match the workspace at start, or the workspace
  changes during the build, the result is `success: false` with a `STUDIO001`
  diagnostic and the *post-build* hash. Stale output is never reported as success
  for a newer hash.
- Diagnostics come from parsed MSBuild/Roslyn text. No compiled assembly is
  loaded, reflected over, or executed by Studio.

## Wiring into the A1 host (when `feature/wl-p5-a-host` lands)

If the host project sits at `WLStyle.Studio/WLStyle.Studio.csproj`, its default
glob would compile these sources twice. Add to that project:

```xml
<ItemGroup>
  <Compile Remove="Editor/**/*.cs" />
  <Compile Remove="Api/Editor*.cs" />
  <ProjectReference Include="Editor/WLStyle.Studio.Editor.csproj" />
</ItemGroup>
```

and in startup:

```csharp
builder.Services.AddEditorServices(
    new EditorWorkspaceOptions { RootPath = studioConfig.StrategyWorkspace,
                                  MaxFiles = 200, MaxFileBytes = 1_048_576 },
    new CompileOptions { DotnetPath = dotnetPath, BuildRoot = scratchRoot,
                         Timeout = TimeSpan.FromSeconds(90), MaxCpuCount = 2,
                         AssemblyReferences = leanReferences });
app.MapEditorEndpoints();
```

The test project `WLStyle.Studio.Tests/Editor/WLStyle.Studio.Editor.Tests.csproj`
is likewise standalone; A1's test project must exclude `Editor/**/*.cs` from its
own glob or reference this project instead. Routine compile tests use a fake
`dotnet` script whose output is the exact diagnostic text captured from a real
build of the fixture (`SyntaxError.cs(7,17): error CS1002`), so they are fast and
do not starve the shared build lock. `RealDotnetBuildProducesSuccessAndLocationDiagnostics`
is `[Explicit]` because it takes `~/tmp/lean-build.lock` and must queue behind
other agents' builds.

## Licences

No third-party libraries. System.* / Microsoft.AspNetCore.* are part of the
.NET 10 SDK (MIT licence). Tests use NUnit 4.2.2 (MIT), NUnit3TestAdapter 4.6.0
(MIT) and Microsoft.NET.Test.Sdk 16.9.4 (MIT), already present in the box's NuGet
cache.
