using System.Text;

namespace WLStyle.Studio.Editor;

/// <summary>Configuration for the Studio-owned strategy workspace.</summary>
public sealed class EditorWorkspaceOptions
{
    /// <summary>Absolute or app-relative path of the strategy workspace root.</summary>
    public string RootPath { get; set; } = string.Empty;

    /// <summary>Only these extensions may be read or written. Defaults to C# sources only.</summary>
    public string[] AllowedExtensions { get; set; } = [".cs"];

    public int MaxFiles { get; set; } = 200;

    public long MaxFileBytes { get; set; } = 1_048_576;
}

/// <summary>
/// App-managed strategy workspace. All access goes through here: relative paths
/// are confined to the root, symlinks are rejected, and only allowlisted source
/// files are visible. Project/package files are never read or written, so a user
/// cannot add references or build targets through the editor.
/// </summary>
public sealed class StrategyWorkspace
{
    private readonly EditorWorkspaceOptions _options;
    private readonly string _root;

    public StrategyWorkspace(EditorWorkspaceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.RootPath))
        {
            throw new EditorValidationException("A strategy workspace root must be configured.");
        }

        _options = options;
        _root = Path.GetFullPath(options.RootPath);

        Directory.CreateDirectory(_root);
        var link = new DirectoryInfo(_root).ResolveLinkTarget(returnFinalTarget: true);
        if (link is not null)
        {
            _root = Path.GetFullPath(link.FullName);
        }

        _root = Path.TrimEndingDirectorySeparator(_root);
    }

    public string RootPath => _root;

    /// <summary>Relative, '/'-separated paths of all allowlisted source files, ordinal sorted.</summary>
    public IReadOnlyList<string> ListFiles()
    {
        var enumeration = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false
        };

        var files = new List<string>();
        foreach (var file in Directory.EnumerateFiles(_root, "*", enumeration))
        {
            if (!IsAllowedExtension(file))
            {
                continue;
            }

            var relative = ToRelative(file);
            ValidateNoSymlink(relative, fileExists: true, throwIfMissing: false);
            files.Add(relative);
        }

        files.Sort(StringComparer.Ordinal);
        if (files.Count > _options.MaxFiles)
        {
            throw new EditorValidationException($"Workspace exceeds the {_options.MaxFiles}-file limit.");
        }

        return files;
    }

    /// <summary>GET shape: {path, text, sourceHash}.</summary>
    public SourceFileDto Read(string relativePath)
    {
        var fullPath = Resolve(relativePath);
        if (!File.Exists(fullPath))
        {
            throw new EditorNotFoundException($"Source file '{relativePath}' does not exist.");
        }

        var bytes = File.ReadAllBytes(fullPath);
        EnsureSize(bytes.Length);
        var format = SourceTextFormat.Detect(bytes);
        return new SourceFileDto(relativePath, format.Decode(bytes), SourceHash.Compute(bytes));
    }

    /// <summary>
    /// PUT with optimistic concurrency. A stale baseSourceHash throws
    /// <see cref="EditorConflictException"/>; the write itself is temp-file plus
    /// rename so readers never see a partially written source.
    /// </summary>
    public SourceFileDto Write(string relativePath, SaveFileRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var fullPath = Resolve(relativePath);

        var fileExists = File.Exists(fullPath);
        var currentBytes = fileExists ? File.ReadAllBytes(fullPath) : [];
        if (fileExists)
        {
            EnsureSize(currentBytes.Length);
        }

        // A missing file has the empty-string hash, so a client can create one
        // with baseSourceHash: "" and cannot accidentally overwrite a new file.
        var currentHash = fileExists ? SourceHash.Compute(currentBytes) : string.Empty;
        if (!SourceHash.Matches(request.BaseSourceHash ?? string.Empty, currentHash))
        {
            throw new EditorConflictException(
                $"Source file '{relativePath}' changed since it was read.", currentHash);
        }

        var format = fileExists ? SourceTextFormat.Detect(currentBytes) : SourceTextFormat.Default();
        var newBytes = format.Encode(SourceTextFormat.NormalizeToLf(request.Text ?? string.Empty));
        EnsureSize(newBytes.Length);

        var directory = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(directory);
        var tempPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       4096, FileOptions.WriteThrough))
            {
                stream.Write(newBytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }

        return new SourceFileDto(relativePath, SourceTextFormat.NormalizeToLf(request.Text ?? string.Empty),
            SourceHash.Compute(newBytes));
    }

    /// <summary>Exact bytes of every allowlisted file, keyed by relative path.</summary>
    public IReadOnlyDictionary<string, byte[]> Snapshot()
    {
        var snapshot = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var relative in ListFiles())
        {
            var fullPath = Resolve(relative);
            if (!File.Exists(fullPath))
            {
                throw new EditorNotFoundException($"Source file '{relative}' disappeared while taking a snapshot.");
            }

            var bytes = File.ReadAllBytes(fullPath);
            EnsureSize(bytes.Length);
            snapshot.Add(relative, bytes);
        }

        return snapshot;
    }

    /// <summary>
    /// Revision of the whole workspace. Used to detect source changes during a
    /// build so stale output can never be reported as success for a newer hash.
    /// </summary>
    public string AggregateHash(IReadOnlyDictionary<string, byte[]>? snapshot = null)
    {
        snapshot ??= Snapshot();
        var builder = new StringBuilder();
        foreach (var pair in snapshot.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            builder.Append(pair.Key).Append('\0').Append(SourceHash.Compute(pair.Value)).Append('\n');
        }

        return SourceHash.Compute(Encoding.UTF8.GetBytes(builder.ToString()));
    }

    private string Resolve(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new EditorPathException("A relative source path is required.");
        }

        if (relativePath.Any(c => c < 0x20 || c == '\0' || c == '\\'))
        {
            throw new EditorPathException($"Invalid source path '{relativePath}'.");
        }

        if (Path.IsPathRooted(relativePath) || relativePath.StartsWith('/'))
        {
            throw new EditorPathException($"Absolute source paths are not allowed: '{relativePath}'.");
        }

        var segments = relativePath.Split('/');
        if (segments.Any(s => s.Length == 0 || s is "." or ".."))
        {
            throw new EditorPathException($"Source path must stay inside the workspace: '{relativePath}'.");
        }

        if (!IsAllowedExtension(relativePath))
        {
            throw new EditorPathException($"Only {string.Join(", ", _options.AllowedExtensions)} files are editable.");
        }

        var fullPath = Path.GetFullPath(Path.Combine(_root, Path.Combine(segments)));
        var relative = Path.GetRelativePath(_root, fullPath);
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            throw new EditorPathException($"Source path escapes the workspace: '{relativePath}'.");
        }

        ValidateNoSymlink(relative, File.Exists(fullPath), throwIfMissing: true);
        return fullPath;
    }

    private void ValidateNoSymlink(string relative, bool fileExists, bool throwIfMissing)
    {
        var current = new DirectoryInfo(_root);
        var segments = relative.Split('/');

        for (var i = 0; i < segments.Length; i++)
        {
            var isLast = i == segments.Length - 1;
            var candidate = Path.Combine(current.FullName, segments[i]);
            var info = isLast && fileExists
                ? new FileInfo(candidate)
                : (FileSystemInfo)new DirectoryInfo(candidate);

            if (!info.Exists)
            {
                if (!isLast && throwIfMissing)
                {
                    // A missing intermediate directory will be created by the
                    // caller; the parent components checked so far are safe.
                    current = new DirectoryInfo(candidate);
                    continue;
                }

                // A new file has no entry to inspect; ResolveLinkTarget on a
                // missing path throws on some platforms, so stop here.
                return;
            }

            var link = isLast && fileExists
                ? ((FileInfo)info).ResolveLinkTarget(returnFinalTarget: true)
                : ((DirectoryInfo)info).ResolveLinkTarget(returnFinalTarget: true);
            if (link is not null)
            {
                throw new EditorPathException($"Symlinks are not allowed in source paths: '{relative}'.");
            }

            if (!isLast)
            {
                current = new DirectoryInfo(candidate);
            }
        }
    }

    private bool IsAllowedExtension(string path)
    {
        var extension = Path.GetExtension(path);
        return _options.AllowedExtensions.Any(e =>
            string.Equals(extension, e, StringComparison.OrdinalIgnoreCase));
    }

    private string ToRelative(string fullPath) =>
        Path.GetRelativePath(_root, fullPath).Replace('\\', '/');

    private void EnsureSize(long length)
    {
        if (length > _options.MaxFileBytes)
        {
            throw new EditorValidationException($"Source file exceeds the {_options.MaxFileBytes}-byte limit.");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Best effort only; the temp name is unique and ends in .tmp.
        }
    }
}
