using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace WLStyle.Studio.Editor;

/// <summary>
/// One strategy's remembered settings. Only structure is checked on write (correct JSON types,
/// bounded lengths); full validation stays at run time, so incomplete or currently invalid
/// values (a user mid-edit) are stored as given.
/// </summary>
public sealed class StrategySettingsData
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement> Unknown { get; set; } = new(StringComparer.Ordinal);

    public string[] Symbols { get; set; } = Array.Empty<string>();
    public string Resolution { get; set; } = string.Empty;
    public string StartDate { get; set; } = string.Empty;
    public string EndDate { get; set; } = string.Empty;
    public decimal? StartingCapital { get; set; }
    public decimal? MarginFactor { get; set; }
    public string Sizer { get; set; } = string.Empty;
    public decimal? SizerAmount { get; set; }
    public decimal? CommissionPerShare { get; set; }
    public decimal? SlippagePercent { get; set; }
    public Dictionary<string, string> Parameters { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>The on-disk envelope of one strategy's settings file.</summary>
public sealed class StrategySettingsFile
{
    public string Id { get; set; } = string.Empty;
    public StrategySettingsData Settings { get; set; } = new();
}

/// <summary>What <see cref="StudioSettingsStore.Read"/> found for one strategy path.</summary>
public sealed record SettingsSnapshot(
    bool Exists, bool Corrupt, string? Id, string Revision, StrategySettingsData Settings);

/// <summary>A PUT whose base revision no longer matches; carries the current revision.</summary>
public sealed class SettingsConflictException(string message, string currentRevision)
    : Exception(message)
{
    public string CurrentRevision { get; } = currentRevision;
}

/// <summary>
/// Studio-owned per-strategy state under <c>&lt;workspace&gt;/.studio/</c>: remembered settings at
/// <c>.studio/strategies/&lt;path&gt;.json</c> with a stable random id. Dot-directories are never
/// reachable through the source API, so these files are only touched through this store. Writes
/// are atomic (flushed same-directory temporary file plus rename) and revision-checked; a corrupt
/// file is reported, never silently overwritten, and never blocks reading or running the source.
/// </summary>
public sealed class StudioSettingsStore
{
    public const long MaxSettingsBytes = 65_536;
    public const int MaxStringLength = 64;
    public const int MaxSymbols = 20;
    public const int MaxParameters = 64;
    public const string StudioDirectory = ".studio";
    public const string StrategiesDirectory = "strategies";

    public static readonly Regex IdPattern = new("^[0-9a-f]{32}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private static readonly string EmptyRevision = SourceHash.Compute(Array.Empty<byte>());

    private readonly StrategyWorkspace _workspace;
    private readonly string _root;

    public StudioSettingsStore(StrategyWorkspace workspace)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _root = workspace.RootPath;
    }

    /// <summary>The workspace-relative settings path of one strategy source path.</summary>
    public string SettingsRelativePath(string strategyPath) => SettingsRelativePathFor(strategyPath);

    /// <summary>The workspace-relative settings path of one strategy source path (static core).</summary>
    public static string SettingsRelativePathFor(string strategyPath)
    {
        ValidateStrategyPath(strategyPath);
        return StudioDirectory + "/" + StrategiesDirectory + "/" + strategyPath + ".json";
    }

    /// <summary>
    /// Reads one strategy's settings. A missing file gives empty settings with the empty revision;
    /// a corrupt file (unreadable, oversized, malformed, unknown fields, invalid id or structure)
    /// is reported as corrupt with its revision and is never overwritten silently.
    /// </summary>
    public SettingsSnapshot Read(string strategyPath)
    {
        lock (_workspace.Gate)
        {
            var pending = _workspace.FinishPendingRename();
            var fullPath = FullPath(SettingsRelativePath(strategyPath));
            _workspace.RefuseIfRenamePending(pending, strategyPath);
            // Link violations are path errors (400), like the source API; a dangling link is
            // caught by the allowMissing pass because LinkTarget is still set.
            StrategyWorkspace.EnsureNoLinksAbsolute(fullPath, allowMissing: true);
            if (!File.Exists(fullPath))
            {
                return new SettingsSnapshot(false, false, null, EmptyRevision, new StrategySettingsData());
            }
            StrategyWorkspace.EnsureNoLinksAbsolute(fullPath, allowMissing: false);
            string revision;
            byte[] bytes;
            try
            {
                revision = ComputeFileHash(fullPath);
                using var stream = WorkspaceFileSystem.OpenRead(fullPath);
                if (stream.Length > MaxSettingsBytes)
                {
                    return new SettingsSnapshot(true, true, null, revision, new StrategySettingsData());
                }
                using var buffer = new MemoryStream((int)stream.Length);
                stream.CopyTo(buffer);
                bytes = buffer.ToArray();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return new SettingsSnapshot(true, true, null, string.Empty, new StrategySettingsData());
            }
            if (!TryParse(bytes, out var file))
            {
                return new SettingsSnapshot(true, true, null, revision, new StrategySettingsData());
            }
            return new SettingsSnapshot(true, false, file.Id, revision, file.Settings);
        }
    }

    /// <summary>
    /// Writes one strategy's settings atomically. The PUT must carry the revision it was based on;
    /// a mismatch throws <see cref="SettingsConflictException"/> with the current revision. The
    /// stable id is kept across writes and created on first write. Structure is validated; values
    /// are not (run time owns full validation).
    /// </summary>
    public SettingsSnapshot Write(string strategyPath, string baseRevision, StrategySettingsData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        ValidateStructure(data);
        lock (_workspace.Gate)
        {
            var pending = _workspace.FinishPendingRename();
            var relative = SettingsRelativePath(strategyPath);
            _workspace.RefuseIfRenamePending(pending, strategyPath);
            var fullPath = FullPath(relative);
            var current = Read(strategyPath);
            if (!string.Equals(current.Revision, baseRevision, StringComparison.OrdinalIgnoreCase))
            {
                throw new SettingsConflictException(
                    $"Settings for '{strategyPath}' changed since they were read.", current.Revision);
            }
            var id = current is { Exists: true, Corrupt: false } && current.Id != null
                ? current.Id
                : NewId();
            var bytes = Serialize(new StrategySettingsFile { Id = id, Settings = data });
            if (bytes.LongLength > MaxSettingsBytes)
            {
                throw new EditorValidationException(
                    $"Settings exceed the {MaxSettingsBytes}-byte limit.");
            }
            WriteAtomic(fullPath, bytes);
            return new SettingsSnapshot(true, false, id, SourceHash.Compute(bytes), data);
        }
    }

    /// <summary>
    /// The strategy id a workspace run records. Created on first need: a missing settings file is
    /// created with a fresh id and empty settings. A corrupt file is left untouched and yields
    /// null (the run proceeds without an id rather than overwriting the file silently). A source
    /// that no longer exists (renamed or deleted while the compile ran) yields null too: no
    /// settings file is created for a path that is not a strategy anymore, and the run has no id.
    /// While a rename record that could not be finished is on disk, no new settings file or id
    /// may appear at a path it names — or at any path, when the record cannot be read and its
    /// paths are unknown.
    /// </summary>
    public string? GetOrCreateId(string strategyPath)
    {
        lock (_workspace.Gate)
        {
            var pending = _workspace.FinishPendingRename();
            if (pending != null && (!pending.PathsKnown
                                    || string.Equals(strategyPath, pending.From, StringComparison.Ordinal)
                                    || string.Equals(strategyPath, pending.To, StringComparison.Ordinal)))
            {
                return null; // mid-rename: no new settings file or id while the record is pending
            }
            try
            {
                _workspace.ValidateSourcePath(strategyPath);
            }
            catch (EditorNotFoundException)
            {
                return null;
            }
            var current = Read(strategyPath);
            if (current.Corrupt)
            {
                return null;
            }
            if (current.Exists)
            {
                return current.Id;
            }
            var written = Write(strategyPath, current.Revision, new StrategySettingsData());
            return written.Id;
        }
    }

    /// <summary>
    /// Moves a leftover settings file aside: settings exist at <paramref name="strategyPath"/>
    /// but the source does not. New, Clone, Rename and Restore to that path must not inherit
    /// them, so the file is moved — without loss, bytes and id intact — to a unique dot-name
    /// next to it that the settings API never reads (strategy paths may not contain dot
    /// segments). Does nothing when there are no settings or the source exists. Returns true
    /// when a file was moved.
    /// </summary>
    public bool MoveLeftoverAside(string strategyPath)
    {
        lock (_workspace.Gate)
        {
            _workspace.FinishPendingRename();
            return MoveLeftoverAsideCore(_workspace, strategyPath) != null;
        }
    }

    /// <summary>The static core of <see cref="MoveLeftoverAside(string)"/>; the caller holds the
    /// workspace lock. Returns the aside path when a file was moved, else null.</summary>
    internal static string? MoveLeftoverAsideCore(StrategyWorkspace workspace, string strategyPath)
    {
        var fullPath = FullPath(workspace, SettingsRelativePathFor(strategyPath));
        StrategyWorkspace.EnsureNoLinksAbsolute(fullPath, allowMissing: true);
        if (!File.Exists(fullPath))
        {
            return null;
        }
        StrategyWorkspace.EnsureNoLinksAbsolute(fullPath, allowMissing: false);
        try
        {
            workspace.ValidateSourcePath(strategyPath);
            return null; // the source exists: these are live settings, not a leftover
        }
        catch (EditorNotFoundException)
        {
        }
        return MoveAsideFile(fullPath);
    }

    /// <summary>
    /// Moves one file to a unique dot-name next to it (".leftover-&lt;guid&gt;-&lt;name&gt;"),
    /// without loss, and syncs the directory. Returns the aside path.
    /// </summary>
    internal static string MoveAsideFile(string fullPath)
    {
        var directory = Path.GetDirectoryName(fullPath)!;
        var asidePath = Path.Combine(directory,
            ".leftover-" + Guid.NewGuid().ToString("N") + "-" + Path.GetFileName(fullPath));
        StrategyWorkspace.EnsureNoLinksAbsolute(asidePath, allowMissing: true);
        WorkspaceFileSystem.MoveNoReplace(fullPath, asidePath);
        SyncDirectory(directory);
        return asidePath;
    }

    private static string FullPath(StrategyWorkspace workspace, string relative)
    {
        var fullPath = Path.GetFullPath(Path.Combine(workspace.RootPath, Path.Combine(relative.Split('/'))));
        var relativeCheck = Path.GetRelativePath(workspace.RootPath, fullPath);
        if (relativeCheck.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relativeCheck))
        {
            throw new EditorPathException($"Studio state path escapes the workspace: '{relative}'.");
        }
        return fullPath;
    }

    public static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>Structural checks only: known fields, correct shapes, bounded lengths.</summary>
    public static void ValidateStructure(StrategySettingsData data)
    {
        if (data.Unknown.Count != 0)
        {
            throw new EditorValidationException("Unrecognized setting: "
                + string.Join(", ", data.Unknown.Keys.OrderBy(key => key, StringComparer.Ordinal)));
        }
        var symbols = data.Symbols ?? Array.Empty<string>();
        if (symbols.Length > MaxSymbols)
        {
            throw new EditorValidationException($"At most {MaxSymbols} symbols are stored.");
        }
        foreach (var symbol in symbols)
        {
            if (symbol == null || symbol.Length > MaxStringLength)
            {
                throw new EditorValidationException(
                    $"Symbols must be strings of at most {MaxStringLength} characters.");
            }
        }
        foreach (var (name, value) in new[]
                 {
                     ("resolution", data.Resolution), ("startDate", data.StartDate),
                     ("endDate", data.EndDate), ("sizer", data.Sizer)
                 })
        {
            if (value != null && value.Length > MaxStringLength)
            {
                throw new EditorValidationException(
                    $"'{name}' must be at most {MaxStringLength} characters.");
            }
        }
        var parameters = data.Parameters ?? new Dictionary<string, string>(StringComparer.Ordinal);
        if (parameters.Count > MaxParameters)
        {
            throw new EditorValidationException($"At most {MaxParameters} parameters are stored.");
        }
        foreach (var (name, value) in parameters)
        {
            if (name == null || name.Length > MaxStringLength
                || value == null || value.Length > MaxStringLength)
            {
                throw new EditorValidationException(
                    $"Parameter names and values must be strings of at most {MaxStringLength} characters.");
            }
        }
    }

    private static bool TryParse(byte[] bytes, out StrategySettingsFile file)
    {
        file = null!;
        try
        {
            var parsed = JsonSerializer.Deserialize<StrategySettingsFile>(bytes, Json);
            if (parsed == null || parsed.Settings == null
                || !IdPattern.IsMatch(parsed.Id ?? string.Empty))
            {
                return false;
            }
            ValidateStructure(parsed.Settings);
            file = parsed;
            return true;
        }
        catch (Exception exception) when (exception is JsonException or EditorValidationException
                                           or NotSupportedException)
        {
            return false;
        }
    }

    private static byte[] Serialize(StrategySettingsFile file) =>
        JsonSerializer.SerializeToUtf8Bytes(file, Json);

    private string FullPath(string relative)
    {
        var fullPath = Path.GetFullPath(Path.Combine(_root, Path.Combine(relative.Split('/'))));
        var relativeCheck = Path.GetRelativePath(_root, fullPath);
        if (relativeCheck.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relativeCheck))
        {
            throw new EditorPathException($"Studio state path escapes the workspace: '{relative}'.");
        }
        return fullPath;
    }

    private static void ValidateStrategyPath(string strategyPath)
    {
        if (string.IsNullOrWhiteSpace(strategyPath) || strategyPath.StartsWith('/')
            || strategyPath.Any(character => character < 0x20 || character == '\\'))
        {
            throw new EditorPathException($"Invalid strategy path '{strategyPath}'.");
        }
        var segments = strategyPath.Split('/');
        if (segments.Any(segment => segment.Length == 0 || segment is "." or ".."
                                    || segment.StartsWith('.')))
        {
            throw new EditorPathException($"Invalid strategy path '{strategyPath}'.");
        }
    }

    private static string ComputeFileHash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sha = System.Security.Cryptography.SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    /// <summary>Flushed same-directory temporary file, atomic rename, then a directory sync.</summary>
    private void WriteAtomic(string fullPath, byte[] bytes)
    {
        var directory = Path.GetDirectoryName(fullPath)!;
        StrategyWorkspace.EnsureNoLinksAbsolute(directory, allowMissing: true);
        WorkspaceFileSystem.CreateDirectory(directory);
        StrategyWorkspace.EnsureNoLinksAbsolute(directory, allowMissing: false);
        var tempPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            StrategyWorkspace.EnsureNoLinksAbsolute(tempPath, allowMissing: true);
            using (var stream = WorkspaceFileSystem.CreateNewWrite(tempPath))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            StrategyWorkspace.EnsureNoLinksAbsolute(directory, allowMissing: false);
            StrategyWorkspace.EnsureNoLinksAbsolute(fullPath, allowMissing: true);
            WorkspaceFileSystem.ReplaceFile(tempPath, fullPath);
            SyncDirectory(directory);
        }
        catch
        {
            StrategyWorkspace.TryDelete(tempPath);
            throw;
        }
    }

    internal static bool SyncDirectory(string directory)
    {
        const int readOnlyDirectory = 0x10000; // O_RDONLY | O_DIRECTORY on Linux
        var fd = open(directory, readOnlyDirectory);
        if (fd < 0)
        {
            return false;
        }
        var result = fsync(fd);
        close(fd);
        return result == 0;
    }

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern int open(string path, int flags);

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern int fsync(int fd);

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);
}
