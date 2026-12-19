using System.Text;

namespace WLStyle.Studio.Editor;

/// <summary>Configuration for the Studio-owned strategy workspace.</summary>
public sealed class EditorWorkspaceOptions
{
    public string RootPath { get; set; } = string.Empty;
    public string[] AllowedExtensions { get; set; } = [".cs"];
    public int MaxFiles { get; set; } = 200;
    public long MaxFileBytes { get; set; } = 1_048_576;
    public long MaxTotalBytes { get; set; } = 8_388_608;
}

/// <summary>Confined, quota-limited access to Studio-managed source files.</summary>
public sealed class StrategyWorkspace
{
    private const int MaxTraversalEntries = 10_000;
    private const int MaxTraversalDepth = 64;
    private readonly EditorWorkspaceOptions _options;
    private readonly string _root;
    private readonly object _gate = new();
    private readonly Action<string>? _log;

    /// <summary>The workspace lock; Studio-owned file operations (settings, trash, strategy
    /// moves) take the same lock so they cannot interleave with reads, writes or snapshots.</summary>
    internal object Gate => _gate;

    public StrategyWorkspace(EditorWorkspaceOptions options, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.RootPath))
        {
            throw new EditorValidationException("A strategy workspace root must be configured.");
        }

        if (options.MaxFiles < 1 || options.MaxFileBytes < 1 || options.MaxTotalBytes < 1)
        {
            throw new EditorValidationException("Workspace file and byte limits must be positive.");
        }

        _options = options;
        _log = log;
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.RootPath));
        EnsureNoLinksAbsolute(_root, allowMissing: true);
        WorkspaceFileSystem.CreateDirectory(_root);
        EnsureNoLinksAbsolute(_root, allowMissing: false);
    }

    public string RootPath => _root;

    /// <summary>Reports a recovery note (a broken rename record set aside, a failed finish) to
    /// the configured log sink, or to standard error when none is configured.</summary>
    internal void ReportLog(string message)
    {
        if (_log != null)
        {
            _log(message);
        }
        else
        {
            Console.Error.WriteLine(message);
        }
    }

    /// <summary>
    /// Finishes a pending rename recorded at .studio/rename.json, if any. Every operation that
    /// takes the workspace lock calls this first, so no operation can slip between the two moves
    /// of a rename; the call is a cheap no-op when no record exists and safe against re-entry.
    /// Returns the still-pending rename when a record is still on disk after the attempt — with
    /// its paths when the record could be read (back), with unknown paths when it could not — so
    /// the caller can refuse operations that might name a half-moved path
    /// (<see cref="RefuseIfRenamePending"/>).
    /// </summary>
    internal WorkspaceRenameRecord.PendingRename? FinishPendingRename() => WorkspaceRenameRecord.FinishPending(this);

    /// <summary>
    /// Refuses an operation that names a path of a rename whose record could not be finished: a
    /// half-moved strategy must not be read, written or given new settings. When the record's
    /// paths are known, only its old and new path are refused; when the record is on disk but
    /// could not be read, its paths are unknown and no operation may name any path. Other
    /// operations — listing, snapshots that name no single strategy — are unaffected.
    /// </summary>
    internal void RefuseIfRenamePending(WorkspaceRenameRecord.PendingRename? pending, string path)
    {
        if (pending == null)
        {
            return;
        }
        if (!pending.PathsKnown)
        {
            throw new EditorRenamePendingException(
                "rename-pending: a rename record is still on disk but could not be read; no" +
                " operation may name a path until the record is removed or the rename finishes.");
        }
        if (string.Equals(path, pending.From, StringComparison.Ordinal)
            || string.Equals(path, pending.To, StringComparison.Ordinal))
        {
            throw new EditorRenamePendingException(
                $"rename-pending: the rename from '{pending.From}' to '{pending.To}' could not be" +
                " finished; no operation may name either path until the rename completes.");
        }
    }

    /// <summary>
    /// Finishes a pending rename, then refuses the path when the pending record names it (or when
    /// the record is on disk but unreadable, so no path can be named)
    /// (<see cref="RefuseIfRenamePending"/>). Endpoints that check the source's existence before
    /// calling into the workspace use this first, so a half-moved path is a 409 "rename-pending"
    /// rather than a 404.
    /// </summary>
    public void RefuseIfRenamePendingPath(string path)
    {
        lock (_gate)
        {
            RefuseIfRenamePending(FinishPendingRename(), path);
        }
    }

    public IReadOnlyList<string> ListFiles()
    {
        lock (_gate)
        {
            FinishPendingRename();
            var files = new List<string>();
            foreach (var (path, length) in EnumerateFilesWithSizes())
            {
                if (files.Count >= _options.MaxFiles)
                {
                    throw new EditorValidationException($"Workspace exceeds the {_options.MaxFiles}-file limit.");
                }

                EnsureSize(length);
                files.Add(ToRelative(path));
            }

            files.Sort(StringComparer.Ordinal);
            return files;
        }
    }

    public SourceFileDto Read(string relativePath)
    {
        lock (_gate)
        {
            _ = ListFiles(); // finishes a pending rename first (and enforces the limits)
            var pending = FinishPendingRename();
            var fullPath = Resolve(relativePath);
            RefuseIfRenamePending(pending, relativePath);
            if (!File.Exists(fullPath))
            {
                throw new EditorNotFoundException($"Source file '{relativePath}' does not exist.");
            }

            var bytes = ReadBounded(fullPath, _options.MaxFileBytes);
            return new SourceFileDto(relativePath, SourceTextFormat.Detect(bytes).Decode(bytes), SourceHash.Compute(bytes));
        }
    }

    public SourceFileDto Write(string relativePath, SaveFileRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_gate)
        {
            var pending = FinishPendingRename();
            var fullPath = Resolve(relativePath);
            RefuseIfRenamePending(pending, relativePath);
            var fileExists = File.Exists(fullPath);
            var files = fileExists ? null : ListFiles();
            byte[] currentBytes = [];
            if (fileExists)
            {
                currentBytes = ReadBounded(fullPath, _options.MaxFileBytes);
            }
            else if (files!.Count >= _options.MaxFiles)
            {
                throw new EditorValidationException($"Workspace exceeds the {_options.MaxFiles}-file limit.");
            }

            var currentHash = fileExists ? SourceHash.Compute(currentBytes) : string.Empty;
            if (!SourceHash.Matches(request.BaseSourceHash ?? string.Empty, currentHash))
            {
                throw new EditorConflictException(
                    $"Source file '{relativePath}' changed since it was read.", currentHash);
            }

            var text = SourceTextFormat.NormalizeToLf(request.Text ?? string.Empty);
            if (Encoding.UTF8.GetByteCount(text) > _options.MaxFileBytes)
            {
                throw new EditorValidationException($"Source file exceeds the {_options.MaxFileBytes}-byte limit.");
            }

            var format = fileExists ? SourceTextFormat.Detect(currentBytes) : SourceTextFormat.Default();
            var newBytes = format.Encode(text);
            EnsureSize(newBytes.Length);
            if (!fileExists)
            {
                var currentTotal = files!.Sum(path => new FileInfo(Resolve(path)).Length);
                if (newBytes.LongLength > _options.MaxTotalBytes - currentTotal)
                {
                    throw new EditorValidationException(
                        $"Workspace exceeds the {_options.MaxTotalBytes}-byte aggregate limit.");
                }
            }
            else if (newBytes.LongLength > currentBytes.LongLength)
            {
                var growth = newBytes.LongLength - currentBytes.LongLength;
                var currentTotal = GetAggregateFileSize();
                if (growth > _options.MaxTotalBytes - currentTotal)
                {
                    throw new EditorValidationException(
                        $"Workspace exceeds the {_options.MaxTotalBytes}-byte aggregate limit.");
                }
            }

            var directory = Path.GetDirectoryName(fullPath)!;
            if (!fileExists)
            {
                // A leftover settings file at this path (settings exist, source does not) must
                // not be inherited by the new file: move it aside, without loss, now that the
                // create has passed every check.
                StudioSettingsStore.MoveLeftoverAsideCore(this, relativePath);
            }
            EnsureNoLinksAbsolute(directory, allowMissing: true);
            WorkspaceFileSystem.CreateDirectory(directory);
            EnsureNoLinksAbsolute(directory, allowMissing: false);
            var tempPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
            try
            {
                EnsureNoLinksAbsolute(tempPath, allowMissing: true);
                using (var stream = WorkspaceFileSystem.CreateNewWrite(tempPath))
                {
                    EnsureNoLinksAbsolute(directory, allowMissing: false);
                    stream.Write(newBytes);
                    stream.Flush(flushToDisk: true);
                }

                EnsureNoLinksAbsolute(directory, allowMissing: false);
                EnsureNoLinksAbsolute(fullPath, allowMissing: true);
                WorkspaceFileSystem.ReplaceFile(tempPath, fullPath);
            }
            catch
            {
                TryDelete(tempPath);
                throw;
            }

            return new SourceFileDto(relativePath, text, SourceHash.Compute(newBytes));
        }
    }

    /// <summary>
    /// Creates a brand-new source file with an atomic no-replace rename (never check-then-write):
    /// an existing target is refused with <see cref="EditorConflictException"/>. Enforces the same
    /// file-count, per-file and aggregate limits as <see cref="Write"/>.
    /// </summary>
    public SourceFileDto CreateNew(string relativePath, string text)
    {
        lock (_gate)
        {
            var pending = FinishPendingRename();
            var fullPath = Resolve(relativePath);
            RefuseIfRenamePending(pending, relativePath);
            if (File.Exists(fullPath))
            {
                var existingHash = SourceHash.Compute(ReadBounded(fullPath, _options.MaxFileBytes));
                throw new EditorConflictException(
                    $"Source file '{relativePath}' already exists.", existingHash);
            }
            var files = ListFiles();
            if (files.Count >= _options.MaxFiles)
            {
                throw new EditorValidationException($"Workspace exceeds the {_options.MaxFiles}-file limit.");
            }

            var normalized = SourceTextFormat.NormalizeToLf(text ?? string.Empty);
            if (Encoding.UTF8.GetByteCount(normalized) > _options.MaxFileBytes)
            {
                throw new EditorValidationException($"Source file exceeds the {_options.MaxFileBytes}-byte limit.");
            }

            var newBytes = SourceTextFormat.Default().Encode(normalized);
            var currentTotal = files.Sum(path => new FileInfo(Resolve(path)).Length);
            if (newBytes.LongLength > _options.MaxTotalBytes - currentTotal)
            {
                throw new EditorValidationException(
                    $"Workspace exceeds the {_options.MaxTotalBytes}-byte aggregate limit.");
            }

            var directory = Path.GetDirectoryName(fullPath)!;
            // A leftover settings file at this path (settings exist, source does not) must not
            // be inherited by the new file: move it aside, without loss, now that the create
            // has passed every check.
            StudioSettingsStore.MoveLeftoverAsideCore(this, relativePath);
            EnsureNoLinksAbsolute(directory, allowMissing: true);
            WorkspaceFileSystem.CreateDirectory(directory);
            EnsureNoLinksAbsolute(directory, allowMissing: false);
            var tempPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
            try
            {
                EnsureNoLinksAbsolute(tempPath, allowMissing: true);
                using (var stream = WorkspaceFileSystem.CreateNewWrite(tempPath))
                {
                    EnsureNoLinksAbsolute(directory, allowMissing: false);
                    stream.Write(newBytes);
                    stream.Flush(flushToDisk: true);
                }

                EnsureNoLinksAbsolute(directory, allowMissing: false);
                EnsureNoLinksAbsolute(fullPath, allowMissing: true);
                WorkspaceFileSystem.MoveNoReplace(tempPath, fullPath);
            }
            catch
            {
                TryDelete(tempPath);
                throw;
            }

            return new SourceFileDto(relativePath, normalized, SourceHash.Compute(newBytes));
        }
    }

    /// <summary>Validates a workspace-relative source path without reading the file.</summary>
    public void ValidateSourcePath(string relativePath)
    {
        lock (_gate)
        {
            FinishPendingRename();
            var fullPath = Resolve(relativePath);
            if (!File.Exists(fullPath))
            {
                throw new EditorNotFoundException($"Source file '{relativePath}' does not exist.");
            }
        }
    }

    public IReadOnlyDictionary<string, byte[]> Snapshot() => Snapshot(null);

    /// <summary>
    /// The scoped compile set: the selected file plus every file under shared/ (shared/**/*.cs),
    /// nothing else. An unrelated broken file cannot block a scoped compile; a broken shared file
    /// can. Throws <see cref="EditorPathException"/> for bad paths and
    /// <see cref="EditorNotFoundException"/> when the selected file does not exist.
    /// </summary>
    public IReadOnlyDictionary<string, byte[]> SnapshotScoped(string selectedPath)
    {
        lock (_gate)
        {
            FinishPendingRename();
            ValidateSourcePath(selectedPath);
            return Snapshot(path => string.Equals(path, selectedPath, StringComparison.Ordinal)
                                   || path.StartsWith("shared/", StringComparison.Ordinal));
        }
    }

    private IReadOnlyDictionary<string, byte[]> Snapshot(Func<string, bool>? include)
    {
        lock (_gate)
        {
            FinishPendingRename();
            var snapshot = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var files = ListFiles();
            long totalBytes = 0;
            foreach (var relative in files)
            {
                if (include != null && !include(relative))
                {
                    continue;
                }
                var fullPath = Resolve(relative);
                var remainingBytes = _options.MaxTotalBytes - totalBytes;
                EnsureNoLinksAbsolute(fullPath, allowMissing: false);
                var fileLength = new FileInfo(fullPath).Length;
                EnsureSize(fileLength);
                if (fileLength > remainingBytes)
                {
                    throw new EditorValidationException("workspace is over the size limit, shrink it.");
                }

                var bytes = ReadBounded(fullPath, Math.Min(_options.MaxFileBytes, remainingBytes));
                totalBytes += bytes.LongLength;
                snapshot.Add(relative, bytes);
            }

            return snapshot;
        }
    }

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

    private IEnumerable<(string Path, long Length)> EnumerateFilesWithSizes()
    {
        var pending = new Stack<(string Path, int Depth)>();
        pending.Push((_root, 0));
        var visitedEntries = 0;
        while (pending.TryPop(out var current))
        {
            EnsureNoLinksAbsolute(current.Path, allowMissing: false);
            foreach (var entry in Directory.EnumerateFileSystemEntries(current.Path))
            {
                if (++visitedEntries > MaxTraversalEntries)
                {
                    throw new EditorValidationException(
                        $"Workspace exceeds the {MaxTraversalEntries}-entry traversal limit.");
                }

                EnsureNoLinksAbsolute(entry, allowMissing: false);
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    // Dot-directories (".git", ".studio", ...) are skipped without descending:
                    // the workspace may be a git repo whose .git would otherwise hit the
                    // traversal-entry limit, and Studio's own files never count as sources.
                    if (Path.GetFileName(entry).StartsWith('.'))
                    {
                        continue;
                    }

                    var depth = current.Depth + 1;
                    if (depth > MaxTraversalDepth)
                    {
                        throw new EditorValidationException(
                            $"Workspace exceeds the {MaxTraversalDepth}-directory traversal depth limit.");
                    }

                    pending.Push((entry, depth));
                    continue;
                }

                // Dot-files (".hidden.cs", AppleDouble "._Foo.cs", Studio's own temporary
                // files) are skipped like dot-directories: a stray dot-file must not break
                // listing, snapshots, compiles, runs or creates.
                if (Path.GetFileName(entry).StartsWith('.'))
                {
                    continue;
                }

                if (!IsAllowedExtension(entry)) continue;
                EnsureNoLinksAbsolute(entry, allowMissing: false);
                yield return (entry, new FileInfo(entry).Length);
            }
        }
    }

    private long GetAggregateFileSize()
    {
        long totalBytes = 0;
        foreach (var (_, length) in EnumerateFilesWithSizes())
        {
            totalBytes = length > _options.MaxTotalBytes - totalBytes
                ? _options.MaxTotalBytes
                : totalBytes + length;
        }

        return totalBytes;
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
        if (segments.Any(segment => segment.Length == 0 || segment is "." or ".."))
        {
            throw new EditorPathException($"Source path must stay inside the workspace: '{relativePath}'.");
        }

        // Dot-segments are refused: ".studio" (Studio's own settings/trash) and ".git" are
        // never reachable through the source API, at any depth.
        if (segments.Any(segment => segment.StartsWith('.')))
        {
            throw new EditorPathException($"Source paths may not contain dot-segments: '{relativePath}'.");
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

        EnsureNoLinksAbsolute(fullPath, allowMissing: true);
        return fullPath;
    }

    private bool IsAllowedExtension(string path)
    {
        var extension = Path.GetExtension(path);
        return _options.AllowedExtensions.Any(allowed =>
            string.Equals(extension, allowed, StringComparison.OrdinalIgnoreCase));
    }

    private string ToRelative(string fullPath) => Path.GetRelativePath(_root, fullPath).Replace('\\', '/');

    private void EnsureSize(long length)
    {
        if (length > _options.MaxFileBytes)
        {
            throw new EditorValidationException($"Source file exceeds the {_options.MaxFileBytes}-byte limit.");
        }
    }

    private static byte[] ReadBounded(string path, long limit)
    {
        EnsureNoLinksAbsolute(path, allowMissing: false);
        using var stream = WorkspaceFileSystem.OpenRead(path);
        if (stream.Length > limit || stream.Length > int.MaxValue)
        {
            throw new EditorValidationException($"Source file exceeds the {limit}-byte read limit.");
        }

        EnsureNoLinksAbsolute(path, allowMissing: false);
        using var buffer = new MemoryStream((int)stream.Length);
        Span<byte> chunk = stackalloc byte[8192];
        while (true)
        {
            EnsureNoLinksAbsolute(path, allowMissing: false);
            var read = stream.Read(chunk);
            if (read == 0) break;
            if (buffer.Length > limit - read)
            {
                throw new EditorValidationException($"Source file exceeds the {limit}-byte read limit.");
            }
            buffer.Write(chunk[..read]);
        }

        return buffer.ToArray();
    }

    internal static void EnsureNoLinksAbsolute(string path, bool allowMissing)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath)!;
        var current = root;
        EnsureNoLinkAt(current, allowMissing: false);
        foreach (var segment in Path.GetRelativePath(root, fullPath)
                     .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                     .Where(segment => segment.Length > 0))
        {
            current = Path.Combine(current, segment);
            EnsureNoLinkAt(current, allowMissing);
        }
    }

    private static void EnsureNoLinkAt(string path, bool allowMissing)
    {
        try
        {
            if (new FileInfo(path).LinkTarget is not null || new DirectoryInfo(path).LinkTarget is not null)
            {
                throw new EditorPathException("Symlinks and reparse points are not allowed in editor paths.");
            }

            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                throw new EditorPathException("Symlinks and reparse points are not allowed in editor paths.");
            }
        }
        catch (FileNotFoundException) when (allowMissing) { }
        catch (DirectoryNotFoundException) when (allowMissing) { }
        catch (IOException ex) when (allowMissing && ex is not FileNotFoundException and not DirectoryNotFoundException)
        {
            throw new EditorPathException("Unable to verify editor path components.");
        }
        catch (UnauthorizedAccessException)
        {
            throw new EditorPathException("Unable to verify editor path components.");
        }
    }

    internal static void TryDelete(string path)
    {
        try
        {
            EnsureNoLinksAbsolute(path, allowMissing: true);
            WorkspaceFileSystem.DeleteFile(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
