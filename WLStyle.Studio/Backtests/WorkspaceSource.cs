using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace QuantConnect.WLStyle.Studio.Backtests;

/// <summary>
/// The workspace source a run build was compiled from, recorded in the run manifest: the selected
/// file's workspace-relative path, one hash per compiled file and one aggregate hash over exactly
/// the compiled set (selected file plus shared/**). Null on built-in catalog runs.
/// </summary>
public sealed record WorkspaceSourceRecord(
    string WorkspacePath,
    string AggregateHash,
    IReadOnlyDictionary<string, string> FileHashes);

/// <summary>Shape checks for a <see cref="WorkspaceSourceRecord"/> read back from a manifest.</summary>
public static class WorkspaceSourceFacts
{
    public static readonly Regex HashPattern = new("^[0-9a-f]{64}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public const int MaxFiles = 200;
    public const int MaxPathBytes = 1024;

    public static bool IsValid(WorkspaceSourceRecord record)
    {
        if (record == null || !IsValidRelativePath(record.WorkspacePath)
            || record.AggregateHash == null || !HashPattern.IsMatch(record.AggregateHash))
        {
            return false;
        }
        var files = record.FileHashes;
        if (files == null || files.Count == 0 || files.Count > MaxFiles)
        {
            return false;
        }
        foreach (var (path, hash) in files)
        {
            if (!IsValidRelativePath(path) || hash == null || !HashPattern.IsMatch(hash))
            {
                return false;
            }
        }
        return files.ContainsKey(record.WorkspacePath);
    }

    private static bool IsValidRelativePath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > MaxPathBytes || path.StartsWith('/')
            || path.Contains('\\') || path.Any(character => character < 0x20))
        {
            return false;
        }
        return path.Split('/').All(segment => segment.Length > 0 && segment is not ("." or ".."));
    }
}

/// <summary>
/// One exact workspace build admitted to a run: the compiled sources, their hashes and the built
/// assembly and portable symbols. The run snapshots these bytes; it never falls back to the
/// configured DLL or an earlier build.
/// </summary>
public sealed record WorkspaceBuild(
    string WorkspacePath,
    string AggregateHash,
    IReadOnlyDictionary<string, string> FileHashes,
    IReadOnlyDictionary<string, byte[]> Sources,
    byte[] Assembly,
    byte[] Symbols);

/// <summary>One recorded source file of a workspace run.</summary>
public sealed record WorkspaceRunSourceFile(string Path, string SourceHash, string Text);

/// <summary>The exact compiled sources of a workspace run, as recorded in its manifest.</summary>
public sealed record WorkspaceRunSource(
    string WorkspacePath,
    string AggregateHash,
    IReadOnlyList<WorkspaceRunSourceFile> Files);

/// <summary>API payload for POST /api/workspace/runs. Unknown JSON properties are rejected.</summary>
public sealed class WorkspaceRunRequest
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement> Unknown { get; set; } = new(StringComparer.Ordinal);

    public string Path { get; set; } = string.Empty;
    public string SourceHash { get; set; } = string.Empty;
    public BacktestSettings Settings { get; set; }
}

/// <summary>The workspace source no longer matches the requested hash; no run was started.</summary>
public sealed class WorkspaceSourceChangedException : InvalidOperationException
{
    public WorkspaceSourceChangedException() : base("The workspace source changed; no run was started.")
    {
    }
}

/// <summary>The workspace compile did not produce a runnable build; no run was started.</summary>
public sealed class WorkspaceCompileFailedException : InvalidOperationException
{
    public WorkspaceCompileFailedException(global::WLStyle.Studio.Editor.WorkspaceCompileResult result)
        : base("The workspace compile failed; no run was started.")
    {
        Result = result;
    }

    public global::WLStyle.Studio.Editor.WorkspaceCompileResult Result { get; }
}

/// <summary>A stored source file no longer matches the hash recorded in the run manifest.</summary>
public sealed class RunSourceMismatchException : InvalidOperationException
{
    public RunSourceMismatchException(string id, string path)
        : base("A stored source file no longer matches the run manifest.")
    {
        Id = id;
        Path = path;
    }

    public string Id { get; }
    public string Path { get; }
}
