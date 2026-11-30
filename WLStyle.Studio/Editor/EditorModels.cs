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
public sealed record CompileRequestDto(
    [property: JsonPropertyName("sourceHash")] string? SourceHash = null);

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

public sealed class EditorValidationException(string message) : Exception(message);

public sealed class EditorPathException(string message) : Exception(message);

public sealed class EditorNotFoundException(string message) : Exception(message);

public sealed class EditorRequestTooLargeException(string message) : Exception(message);

public sealed class EditorCompileBusyException(string message) : Exception(message);

public sealed class EditorConflictException(string message, string currentSourceHash) : Exception(message)
{
    public string CurrentSourceHash { get; } = currentSourceHash;
}
