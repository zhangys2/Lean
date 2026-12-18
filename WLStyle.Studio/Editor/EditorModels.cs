using System.Text.Json.Serialization;

namespace WLStyle.Studio.Editor;

/// <summary>Wire shape of GET/PUT /api/editor/files/{path}.</summary>
public sealed record SourceFileDto(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("sourceHash")] string SourceHash);

/// <summary>Wire shape of PUT /api/editor/files/{path}.</summary>
public sealed record SaveFileRequest(
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("baseSourceHash")] string BaseSourceHash);

/// <summary>Wire shape of GET /api/editor/files.</summary>
public sealed record EditorFileListDto(
    [property: JsonPropertyName("files")] IReadOnlyList<string> Files);

/// <summary>Wire shape of the body of POST /api/editor/compile.</summary>
/// <param name="SourceHash">
/// Whole-workspace aggregate hash, or the selected file's hash when <see cref="Path"/> is set.
/// </param>
/// <param name="Path">Optional workspace-relative file: compiles that file plus shared/** only.</param>
public sealed record CompileRequestDto(
    [property: JsonPropertyName("sourceHash")] string? SourceHash = null,
    [property: JsonPropertyName("path")] string? Path = null);

/// <summary>Wire shape of one diagnostic in a compile result.</summary>
public sealed record CompileDiagnosticDto(
    [property: JsonPropertyName("file")] string File,
    [property: JsonPropertyName("line")] int Line,
    [property: JsonPropertyName("column")] int Column,
    [property: JsonPropertyName("endLine")] int EndLine,
    [property: JsonPropertyName("endColumn")] int EndColumn,
    [property: JsonPropertyName("severity")] string Severity,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("message")] string Message);

/// <summary>Wire shape of POST /api/editor/compile.</summary>
public sealed record CompileResultDto(
    [property: JsonPropertyName("sourceHash")] string SourceHash,
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("durationMs")] long DurationMs,
    [property: JsonPropertyName("diagnostics")] IReadOnlyList<CompileDiagnosticDto> Diagnostics);

/// <summary>Outcome of a workspace run build (<see cref="CompileService.CompileWorkspaceAsync"/>).</summary>
public enum WorkspaceCompileOutcome
{
    Success,
    /// <summary>The selected file (or a compiled shared file) no longer matches; no output is kept.</summary>
    SourceChanged,
    Failed,
    /// <summary>The caller cancelled (client disconnect); no output is kept and no run may start.</summary>
    Cancelled
}

/// <summary>
/// Result of a workspace run build. <see cref="Sources"/>, <see cref="Assembly"/> and
/// <see cref="Symbols"/> are present only on <see cref="WorkspaceCompileOutcome.Success"/>;
/// <see cref="AggregateHash"/> is the aggregate hash over exactly the compiled sources.
/// <see cref="TypeDeclarations"/> maps each compiled type to the workspace-relative files that
/// declare it (from the build's portable pdb); null when the symbols could not be read.
/// </summary>
public sealed record WorkspaceCompileResult(
    WorkspaceCompileOutcome Outcome,
    string SourceHash,
    string AggregateHash,
    long DurationMs,
    IReadOnlyList<CompileDiagnosticDto> Diagnostics,
    IReadOnlyDictionary<string, byte[]> Sources,
    byte[] Assembly,
    byte[] Symbols,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? TypeDeclarations = null);

public sealed class EditorValidationException(string message) : Exception(message);

public sealed class EditorPathException(string message) : Exception(message);

public sealed class EditorNotFoundException(string message) : Exception(message);

public sealed class EditorRequestTooLargeException(string message) : Exception(message);

public sealed class EditorCompileBusyException(string message) : Exception(message);

/// <summary>
/// A strategy path is mid-rename: the recovery record could not be finished (an I/O error or a
/// link), so no operation may name the record's old or new path until the rename completes.
/// Mapped to 409 with the error "rename-pending".
/// </summary>
public sealed class EditorRenamePendingException(string message) : Exception(message);

public sealed class EditorConflictException(string message, string currentSourceHash) : Exception(message)
{
    public string CurrentSourceHash { get; } = currentSourceHash;
}
