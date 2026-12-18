using System.Text.Json;
using System.Text.RegularExpressions;

namespace WLStyle.Studio.Editor;

/// <summary>One recoverable trash entry.</summary>
public sealed record TrashEntryInfo(string Id, string Path, DateTimeOffset DeletedUtc, bool HasSettings);

/// <summary>The recorded origin of one trash entry, written before any file moves.</summary>
public sealed class TrashOrigin
{
    public string Path { get; set; } = string.Empty;
    public string SourceHash { get; set; } = string.Empty;
    public string? SettingsPath { get; set; }
    public string? SettingsHash { get; set; }
    public DateTimeOffset DeletedUtc { get; set; }
}

/// <summary>
/// Strategy-file lifecycle operations on the workspace: create (no-replace), clone (with
/// settings copied under a new id), rename/move (source plus settings, id kept), delete to a
/// recoverable trash, trash list/restore, and writing a run's source back as a new file.
///
/// Every operation holds the workspace lock, refuses links, respects the configured file and
/// size limits, and never overwrites an existing target (atomic no-replace renames, not
/// check-then-write). Rename and delete are refused while a compile is running; the compile's
/// post-build aggregate re-check independently discards any build whose sources moved mid-build.
///
/// Two-file operations define their order so a failure between the moves loses neither file and
/// the leftover state is recoverable:
/// - rename checks everything before moving anything (compile idle, source exists, source hash,
///   different target, target source absent, target settings absent or a leftover), moves a
///   leftover settings file at the target aside, then moves the source, then the settings; a
///   failed source move leaves the settings untouched at the old path, and an interrupted rename
///   is completed by a retry (the source already at the target is recognized by its hash);
/// - delete writes origin.json (with content hashes) first, then moves the source, then the
///   settings; restore checks both targets and compares hashes before moving either file, so a
///   refusal leaves the trash entry complete.
/// A settings file whose source does not exist is a leftover: New, Clone, Rename and Restore to
/// that path never inherit it — it is moved aside, without loss, to a unique dot-name the
/// settings API never reads (restoring the trash entry it belongs to, same hash, uses it).
/// </summary>
public sealed class WorkspaceStrategyFiles
{
    public const string TrashDirectoryName = "trash";
    public const long MaxTrashOriginBytes = 16_384;

    private static readonly Regex TrashIdPattern = new("^[0-9]{8}-[0-9]{6}-[0-9a-f]{8}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly StrategyWorkspace _workspace;
    private readonly StudioSettingsStore _settings;
    private readonly CompileService _compile;
    private readonly EditorWorkspaceOptions _options;
    private readonly string _root;

    public WorkspaceStrategyFiles(StrategyWorkspace workspace, StudioSettingsStore settings,
        CompileService compile, EditorWorkspaceOptions options)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _compile = compile ?? throw new ArgumentNullException(nameof(compile));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _root = workspace.RootPath;
    }

    /// <summary>Test seam: returning true injects a failure at the named point ("between-moves").</summary>
    internal Func<string, bool>? FaultSeam { get; set; }

    private void Fault(string point)
    {
        if (FaultSeam?.Invoke(point) == true)
        {
            throw new IOException("Injected failure at " + point + ".");
        }
    }

    /// <summary>
    /// Clones a workspace strategy file: the strategy class declared in that file (found from the
    /// scoped snapshot: the file plus shared/**) is renamed through syntax tokens to match the
    /// target file name, created no-replace, and the settings are copied under a new id. A
    /// strategy whose partial parts span several files cannot be cloned into one file and is
    /// refused rather than copied broken.
    /// </summary>
    public SourceFileDto CloneFromWorkspace(string fromPath, string toPath)
    {
        lock (_workspace.Gate)
        {
            var snapshot = _workspace.SnapshotScoped(fromPath);
            var scan = WorkspaceParameters.Scan(snapshot, fromPath);
            if (scan.StrategyTypeName == null)
            {
                throw new EditorValidationException(
                    $"'{fromPath}' does not declare exactly one strategy class reachable from WLStrategyBase.");
            }
            if (scan.StrategyPartPaths.Count > 1)
            {
                throw new EditorValidationException(
                    $"'{fromPath}' is one part of a partial strategy class spanning several files; " +
                    "clone the file that declares the whole class.");
            }
            var oldName = SimpleName(scan.StrategyTypeName);
            var className = StrategySourceEditor.ClassNameForPath(toPath);
            if (!StrategySourceEditor.IsValidClassName(className))
            {
                throw new EditorValidationException(
                    $"'{className}' is not a valid C# class name (identifier, not a keyword).");
            }
            var bytes = snapshot[fromPath];
            var text = SourceTextFormat.Detect(bytes).Decode(bytes);
            var renamed = StrategySourceEditor.RenameClass(text, oldName, className, out var reason)
                ?? throw new EditorValidationException(
                    $"The strategy class '{oldName}' could not be renamed in '{fromPath}': {reason}.");
            return Clone(fromPath, toPath, renamed);
        }
    }

    private static string SimpleName(string fullName)
    {
        var index = fullName.LastIndexOfAny(['.', '+']);
        return index < 0 ? fullName : fullName[(index + 1)..];
    }

    /// <summary>
    /// Creates a brand-new source file; an existing target is a conflict. A leftover settings
    /// file at the target (settings exist, source does not) is moved aside first, without loss,
    /// so the new file never inherits it.
    /// </summary>
    public SourceFileDto CreateNew(string path, string text)
    {
        lock (_workspace.Gate)
        {
            _settings.MoveLeftoverAside(path);
            return _workspace.CreateNew(path, text);
        }
    }

    /// <summary>
    /// Clones a workspace strategy: the renamed source text is created at the target (no-replace)
    /// and the source's settings are copied under a new id. A corrupt source settings file
    /// refuses the clone rather than silently dropping the settings. A leftover settings file at
    /// the target (settings exist, source does not) is moved aside, without loss, so the copy
    /// never inherits it; an existing target source is a conflict.
    /// </summary>
    public SourceFileDto Clone(string fromPath, string toPath, string newText)
    {
        lock (_workspace.Gate)
        {
            var snapshot = _settings.Read(fromPath);
            if (snapshot.Corrupt)
            {
                throw new EditorValidationException(
                    $"Settings for '{fromPath}' are corrupt; repair them before cloning.");
            }
            _settings.MoveLeftoverAside(toPath);
            var created = _workspace.CreateNew(toPath, newText);
            if (snapshot.Exists)
            {
                // The target settings file is absent, so the store mints a new id for the copy.
                var target = _settings.Read(toPath);
                _settings.Write(toPath, target.Revision, snapshot.Settings);
            }
            return created;
        }
    }

    /// <summary>
    /// Renames/moves a strategy, keeping the settings id. Everything is checked before anything
    /// moves: no compile running, the source exists and matches the expected hash, the target
    /// differs from the source (same path: 400, nothing touched), the target source is absent,
    /// and the target settings are absent or a leftover. A leftover settings file at the target
    /// is moved aside first (never inherited, never deleted); then the source moves, then the
    /// settings. A failed source move leaves the settings untouched at the old path. An
    /// interrupted rename is completed by a retry: a source already at the target with the
    /// expected hash is recognized as this rename's own earlier move.
    /// </summary>
    public void Rename(string fromPath, string toPath, string expectedSourceHash)
    {
        lock (_workspace.Gate)
        {
            EnsureNoCompileRunning();
            var fromFull = ResolveTarget(fromPath); // path shape, containment, extension, links
            var sourceExists = File.Exists(fromFull);
            if (sourceExists)
            {
                var source = _workspace.Read(fromPath); // validates the path and the existence
                if (!SourceHash.Matches(expectedSourceHash ?? string.Empty, source.SourceHash))
                {
                    throw new EditorConflictException(
                        $"Source file '{fromPath}' changed since it was read.", source.SourceHash);
                }
            }
            var toFull = ResolveTarget(toPath);
            if (string.Equals(fromPath, toPath, StringComparison.Ordinal))
            {
                throw new EditorValidationException(
                    $"'{toPath}' is the same path as '{fromPath}'; nothing was moved.");
            }

            if (sourceExists)
            {
                if (File.Exists(toFull))
                {
                    throw new EditorConflictException($"Source file '{toPath}' already exists.",
                        ComputeFileHash(toFull));
                }

                var fromSettingsFull = FullPath(_settings.SettingsRelativePath(fromPath));
                var toSettingsFull = FullPath(_settings.SettingsRelativePath(toPath));
                var hasSettings = File.Exists(fromSettingsFull);
                if (hasSettings)
                {
                    StrategyWorkspace.EnsureNoLinksAbsolute(fromSettingsFull, allowMissing: false);
                }
                if (File.Exists(toSettingsFull))
                {
                    // The target source is absent (checked above), so these settings are a
                    // leftover: move them aside, without loss, before anything else moves.
                    StrategyWorkspace.EnsureNoLinksAbsolute(toSettingsFull, allowMissing: false);
                    _settings.MoveLeftoverAside(toPath);
                }

                Fault("source-move");
                var directory = Path.GetDirectoryName(toFull)!;
                StrategyWorkspace.EnsureNoLinksAbsolute(directory, allowMissing: true);
                WorkspaceFileSystem.CreateDirectory(directory);
                StrategyWorkspace.EnsureNoLinksAbsolute(directory, allowMissing: false);
                StrategyWorkspace.EnsureNoLinksAbsolute(fromFull, allowMissing: false);
                WorkspaceFileSystem.MoveNoReplace(fromFull, toFull);
                Fault("between-moves");

                if (hasSettings)
                {
                    var settingsDirectory = Path.GetDirectoryName(toSettingsFull)!;
                    StrategyWorkspace.EnsureNoLinksAbsolute(settingsDirectory, allowMissing: true);
                    WorkspaceFileSystem.CreateDirectory(settingsDirectory);
                    StrategyWorkspace.EnsureNoLinksAbsolute(settingsDirectory, allowMissing: false);
                    WorkspaceFileSystem.MoveNoReplace(fromSettingsFull, toSettingsFull);
                    StudioSettingsStore.SyncDirectory(Path.GetDirectoryName(fromSettingsFull)!);
                }
                StudioSettingsStore.SyncDirectory(Path.GetDirectoryName(fromFull)!);
                return;
            }

            // The source is gone from the old path. A retry of an interrupted rename finds it at
            // the target with the expected hash; anything else is a plain conflict or a 404.
            if (File.Exists(toFull))
            {
                var targetHash = ComputeFileHash(toFull);
                if (!SourceHash.Matches(expectedSourceHash ?? string.Empty, targetHash))
                {
                    throw new EditorConflictException($"Source file '{toPath}' already exists.", targetHash);
                }
                CompleteInterruptedRename(fromPath, toPath);
                return;
            }
            throw new EditorNotFoundException($"Source file '{fromPath}' does not exist.");
        }
    }

    /// <summary>
    /// Completes the settings phase of an interrupted rename whose source already moved to the
    /// target (recognized by its hash). Settings still at the old path move over; settings
    /// already at the target mean the rename finished; live settings put at the target meanwhile
    /// are a conflict, never overwritten.
    /// </summary>
    private void CompleteInterruptedRename(string fromPath, string toPath)
    {
        var fromSettingsFull = FullPath(_settings.SettingsRelativePath(fromPath));
        var toSettingsFull = FullPath(_settings.SettingsRelativePath(toPath));
        var hasSettings = File.Exists(fromSettingsFull);
        var targetExists = File.Exists(toSettingsFull);
        if (hasSettings)
        {
            StrategyWorkspace.EnsureNoLinksAbsolute(fromSettingsFull, allowMissing: false);
        }
        if (targetExists)
        {
            StrategyWorkspace.EnsureNoLinksAbsolute(toSettingsFull, allowMissing: false);
        }
        if (!hasSettings)
        {
            return; // settings already moved (or the source never had any): the rename is done
        }
        if (targetExists)
        {
            throw new EditorConflictException(
                $"Settings for '{toPath}' already exist.", ComputeFileHash(toSettingsFull));
        }
        var directory = Path.GetDirectoryName(toSettingsFull)!;
        StrategyWorkspace.EnsureNoLinksAbsolute(directory, allowMissing: true);
        WorkspaceFileSystem.CreateDirectory(directory);
        StrategyWorkspace.EnsureNoLinksAbsolute(directory, allowMissing: false);
        WorkspaceFileSystem.MoveNoReplace(fromSettingsFull, toSettingsFull);
        StudioSettingsStore.SyncDirectory(Path.GetDirectoryName(fromSettingsFull)!);
    }

    /// <summary>
    /// Deletes a strategy into the trash: origin.json (with content hashes) is written first,
    /// then the source moves, then the settings. Nothing is deleted permanently.
    /// </summary>
    public string Delete(string path, string expectedSourceHash)
    {
        lock (_workspace.Gate)
        {
            EnsureNoCompileRunning();
            var source = _workspace.Read(path); // validates the path and the file's existence
            if (!SourceHash.Matches(expectedSourceHash ?? string.Empty, source.SourceHash))
            {
                throw new EditorConflictException(
                    $"Source file '{path}' changed since it was read.", source.SourceHash);
            }
            var settingsRelative = _settings.SettingsRelativePath(path);
            var settingsFull = FullPath(settingsRelative);
            var hasSettings = File.Exists(settingsFull);
            string? settingsHash = null;
            if (hasSettings)
            {
                StrategyWorkspace.EnsureNoLinksAbsolute(settingsFull, allowMissing: false);
                settingsHash = ComputeFileHash(settingsFull);
            }

            var entryId = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss",
                    System.Globalization.CultureInfo.InvariantCulture)
                + "-" + Guid.NewGuid().ToString("N", System.Globalization.CultureInfo.InvariantCulture)[..8];
            var entryRelative = StudioSettingsStore.StudioDirectory + "/" + TrashDirectoryName + "/" + entryId;
            var entryFull = FullPath(entryRelative);
            StrategyWorkspace.EnsureNoLinksAbsolute(entryFull, allowMissing: true);
            WorkspaceFileSystem.CreateDirectory(entryFull);
            StrategyWorkspace.EnsureNoLinksAbsolute(entryFull, allowMissing: false);

            // The origin record comes first so every intermediate state is recoverable.
            var origin = new TrashOrigin
            {
                Path = path,
                SourceHash = source.SourceHash,
                SettingsPath = hasSettings ? settingsRelative : null,
                SettingsHash = settingsHash,
                DeletedUtc = DateTimeOffset.UtcNow
            };
            WriteNewFile(FullPath(entryRelative + "/origin.json"),
                JsonSerializer.SerializeToUtf8Bytes(origin, Json));
            Fault("between-moves");

            var sourceFull = FullPath(path);
            StrategyWorkspace.EnsureNoLinksAbsolute(sourceFull, allowMissing: false);
            WorkspaceFileSystem.MoveNoReplace(sourceFull, FullPath(entryRelative + "/source"));
            Fault("between-moves");

            if (hasSettings)
            {
                WorkspaceFileSystem.MoveNoReplace(settingsFull, FullPath(entryRelative + "/settings"));
                StudioSettingsStore.SyncDirectory(Path.GetDirectoryName(settingsFull)!);
            }
            StudioSettingsStore.SyncDirectory(Path.GetDirectoryName(sourceFull)!);
            StudioSettingsStore.SyncDirectory(entryFull);
            return entryId;
        }
    }

    /// <summary>Lists the recoverable trash entries; entries with an unreadable origin are skipped.</summary>
    public IReadOnlyList<TrashEntryInfo> ListTrash()
    {
        lock (_workspace.Gate)
        {
            var trashFull = FullPath(StudioSettingsStore.StudioDirectory + "/" + TrashDirectoryName);
            var entries = new List<TrashEntryInfo>();
            if (!Directory.Exists(trashFull))
            {
                return entries;
            }
            StrategyWorkspace.EnsureNoLinksAbsolute(trashFull, allowMissing: false);
            foreach (var directory in Directory.EnumerateDirectories(trashFull))
            {
                var id = Path.GetFileName(directory);
                if (!TrashIdPattern.IsMatch(id))
                {
                    continue;
                }
                try
                {
                    StrategyWorkspace.EnsureNoLinksAbsolute(directory, allowMissing: false);
                    var origin = ReadOrigin(directory);
                    if (origin != null)
                    {
                        entries.Add(new TrashEntryInfo(id, origin.Path, origin.DeletedUtc,
                            origin.SettingsPath != null));
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                                   or EditorPathException or JsonException)
                {
                    // An unreadable entry is skipped, never served.
                }
            }
            entries.Sort((left, right) => string.CompareOrdinal(right.Id, left.Id));
            return entries;
        }
    }

    /// <summary>
    /// Restores one trash entry to the original path (or <paramref name="targetPath"/>). Both
    /// targets are checked and hashes compared before either file moves, so a refusal leaves the
    /// trash entry complete. Files already back in place with the recorded bytes are skipped; a
    /// different existing target is a conflict, never overwritten; a leftover settings file at
    /// the target (settings exist, source does not) is moved aside without loss — unless its
    /// hash matches the entry's settings, in which case it is the entry's own file coming back
    /// and is used. The entry is removed only when every file is back.
    /// </summary>
    public string RestoreTrash(string entryId, string? targetPath)
    {
        if (string.IsNullOrEmpty(entryId) || !TrashIdPattern.IsMatch(entryId))
        {
            throw new EditorPathException("A valid trash entry id is required.");
        }
        lock (_workspace.Gate)
        {
            var entryRelative = StudioSettingsStore.StudioDirectory + "/" + TrashDirectoryName + "/" + entryId;
            var entryFull = FullPath(entryRelative);
            StrategyWorkspace.EnsureNoLinksAbsolute(entryFull, allowMissing: false);
            if (!Directory.Exists(entryFull))
            {
                throw new EditorNotFoundException($"Trash entry '{entryId}' does not exist.");
            }
            var origin = ReadOrigin(entryFull)
                ?? throw new EditorValidationException($"Trash entry '{entryId}' has no readable origin record.");
            var target = targetPath ?? origin.Path;
            var targetFull = ResolveTarget(target);

            var entrySource = FullPath(entryRelative + "/source");
            var entrySettings = FullPath(entryRelative + "/settings");
            var settingsTarget = FullPath(_settings.SettingsRelativePath(target));

            // Phase 1: check both targets and compare hashes; move nothing.
            bool moveSource;
            if (File.Exists(entrySource))
            {
                StrategyWorkspace.EnsureNoLinksAbsolute(entrySource, allowMissing: false);
                VerifyHash(entrySource, origin.SourceHash, entryId);
                if (File.Exists(targetFull))
                {
                    StrategyWorkspace.EnsureNoLinksAbsolute(targetFull, allowMissing: false);
                    var existingHash = ComputeFileHash(targetFull);
                    if (!string.Equals(existingHash, origin.SourceHash, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new EditorConflictException("The restore target already exists.", existingHash);
                    }
                    moveSource = false; // already back in place with the recorded bytes
                }
                else
                {
                    EnsureCanAddFile(new FileInfo(entrySource).Length, targetFull);
                    moveSource = true;
                }
            }
            else
            {
                // The entry's source file is gone: it must already be back with the recorded bytes.
                if (!File.Exists(targetFull))
                {
                    throw new EditorValidationException(
                        $"Trash entry '{entryId}' is incomplete: the source file is neither in the entry nor back in place.");
                }
                StrategyWorkspace.EnsureNoLinksAbsolute(targetFull, allowMissing: false);
                if (!string.Equals(ComputeFileHash(targetFull), origin.SourceHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new EditorValidationException(
                        $"Trash entry '{entryId}' is incomplete: the source file is neither in the entry nor back in place.");
                }
                moveSource = false;
            }

            var moveSettings = false;
            var asideLeftover = false;
            if (origin.SettingsPath != null)
            {
                if (File.Exists(entrySettings))
                {
                    StrategyWorkspace.EnsureNoLinksAbsolute(entrySettings, allowMissing: false);
                    VerifyHash(entrySettings, origin.SettingsHash ?? string.Empty, entryId);
                    if (File.Exists(settingsTarget))
                    {
                        StrategyWorkspace.EnsureNoLinksAbsolute(settingsTarget, allowMissing: false);
                        var existingHash = ComputeFileHash(settingsTarget);
                        if (string.Equals(existingHash, origin.SettingsHash, StringComparison.OrdinalIgnoreCase))
                        {
                            // The entry's own settings are already back (same hash): use them.
                            moveSettings = false;
                        }
                        else if (File.Exists(targetFull))
                        {
                            throw new EditorConflictException("The restore target already exists.", existingHash);
                        }
                        else
                        {
                            // A leftover that is not the entry's: move it aside, without loss.
                            asideLeftover = true;
                            moveSettings = true;
                        }
                    }
                    else
                    {
                        moveSettings = true;
                    }
                }
                else
                {
                    // The entry's settings file is gone: it must already be back with the recorded bytes.
                    if (!File.Exists(settingsTarget))
                    {
                        throw new EditorValidationException(
                            $"Trash entry '{entryId}' is incomplete: the settings file is neither in the entry nor back in place.");
                    }
                    StrategyWorkspace.EnsureNoLinksAbsolute(settingsTarget, allowMissing: false);
                    if (!string.Equals(ComputeFileHash(settingsTarget), origin.SettingsHash, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new EditorValidationException(
                            $"Trash entry '{entryId}' is incomplete: the settings file is neither in the entry nor back in place.");
                    }
                }
            }

            // Phase 2: only now move anything.
            if (asideLeftover)
            {
                _settings.MoveLeftoverAside(target);
            }
            if (moveSource)
            {
                var directory = Path.GetDirectoryName(targetFull)!;
                StrategyWorkspace.EnsureNoLinksAbsolute(directory, allowMissing: true);
                WorkspaceFileSystem.CreateDirectory(directory);
                StrategyWorkspace.EnsureNoLinksAbsolute(directory, allowMissing: false);
                WorkspaceFileSystem.MoveNoReplace(entrySource, targetFull);
            }
            if (moveSettings)
            {
                var directory = Path.GetDirectoryName(settingsTarget)!;
                StrategyWorkspace.EnsureNoLinksAbsolute(directory, allowMissing: true);
                WorkspaceFileSystem.CreateDirectory(directory);
                StrategyWorkspace.EnsureNoLinksAbsolute(directory, allowMissing: false);
                WorkspaceFileSystem.MoveNoReplace(entrySettings, settingsTarget);
                StudioSettingsStore.SyncDirectory(directory);
            }
            if (moveSource)
            {
                StudioSettingsStore.SyncDirectory(Path.GetDirectoryName(targetFull)!);
            }

            // Every file is back: remove the entry (origin record last removed with the folder).
            StrategyWorkspace.EnsureNoLinksAbsolute(entryFull, allowMissing: false);
            Directory.Delete(entryFull, recursive: true);
            return target;
        }
    }

    private void EnsureNoCompileRunning()
    {
        if (_compile.IsBusy)
        {
            throw new EditorCompileBusyException("A compile is running; strategy file changes are refused.");
        }
    }

    private void EnsureCanAddFile(long bytes, string targetFull)
    {
        if (File.Exists(targetFull))
        {
            return; // replacing nothing new; existence is handled by the caller
        }
        var files = _workspace.ListFiles();
        if (files.Count >= _options.MaxFiles)
        {
            throw new EditorValidationException($"Workspace exceeds the {_options.MaxFiles}-file limit.");
        }
        if (bytes > _options.MaxFileBytes)
        {
            throw new EditorValidationException($"Source file exceeds the {_options.MaxFileBytes}-byte limit.");
        }
        long total = 0;
        foreach (var relative in files)
        {
            total += new FileInfo(FullPath(relative)).Length;
        }
        if (bytes > _options.MaxTotalBytes - total)
        {
            throw new EditorValidationException(
                $"Workspace exceeds the {_options.MaxTotalBytes}-byte aggregate limit.");
        }
    }

    /// <summary>
    /// The full path of a workspace-relative source path that may not exist yet, after the same
    /// segment, containment, extension and link checks the source API applies.
    /// </summary>
    private string ResolveTarget(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith('/') || Path.IsPathRooted(path)
            || path.Any(character => character < 0x20 || character == '\\'))
        {
            throw new EditorPathException($"Invalid source path '{path}'.");
        }
        var segments = path.Split('/');
        if (segments.Any(segment => segment.Length == 0 || segment is "." or ".."
                                    || segment.StartsWith('.')))
        {
            throw new EditorPathException($"Invalid source path '{path}'.");
        }
        var extension = Path.GetExtension(path);
        if (!_options.AllowedExtensions.Any(allowed =>
                string.Equals(extension, allowed, StringComparison.OrdinalIgnoreCase)))
        {
            throw new EditorPathException(
                $"Only {string.Join(", ", _options.AllowedExtensions)} files are editable.");
        }
        var fullPath = Path.GetFullPath(Path.Combine(_root, Path.Combine(segments)));
        var relative = Path.GetRelativePath(_root, fullPath);
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            throw new EditorPathException($"Source path escapes the workspace: '{path}'.");
        }
        StrategyWorkspace.EnsureNoLinksAbsolute(fullPath, allowMissing: true);
        return fullPath;
    }

    private string FullPath(string relative)
    {
        var fullPath = Path.GetFullPath(Path.Combine(_root, Path.Combine(relative.Split('/'))));
        var check = Path.GetRelativePath(_root, fullPath);
        if (check.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(check))
        {
            throw new EditorPathException($"Path escapes the workspace: '{relative}'.");
        }
        return fullPath;
    }

    private TrashOrigin? ReadOrigin(string entryFull)
    {
        var originPath = Path.Combine(entryFull, "origin.json");
        StrategyWorkspace.EnsureNoLinksAbsolute(originPath, allowMissing: false);
        using var stream = WorkspaceFileSystem.OpenRead(originPath);
        if (stream.Length > MaxTrashOriginBytes)
        {
            return null;
        }
        using var buffer = new MemoryStream((int)stream.Length);
        stream.CopyTo(buffer);
        TrashOrigin? origin;
        try
        {
            origin = JsonSerializer.Deserialize<TrashOrigin>(buffer.ToArray(), Json);
        }
        catch (JsonException)
        {
            return null;
        }
        if (origin == null || string.IsNullOrEmpty(origin.Path)
            || !HashFacts.IsHash(origin.SourceHash))
        {
            return null;
        }
        return origin;
    }

    private static void VerifyHash(string path, string expectedHash, string entryId)
    {
        if (ComputeFileHash(path) != expectedHash)
        {
            throw new EditorValidationException(
                $"Trash entry '{entryId}' no longer matches its recorded hash.");
        }
    }

    private static string ComputeFileHash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var sha = System.Security.Cryptography.SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    private static void WriteNewFile(string fullPath, byte[] bytes)
    {
        var directory = Path.GetDirectoryName(fullPath)!;
        StrategyWorkspace.EnsureNoLinksAbsolute(directory, allowMissing: false);
        StrategyWorkspace.EnsureNoLinksAbsolute(fullPath, allowMissing: true);
        using (var stream = WorkspaceFileSystem.CreateNewWrite(fullPath))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        StudioSettingsStore.SyncDirectory(directory);
    }

    /// <summary>Local hash shape check (the web app's WorkspaceSourceFacts is not referenced here).</summary>
    private static class HashFacts
    {
        private static readonly Regex HashPattern = new("^[0-9a-f]{64}$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static bool IsHash(string? hash) => hash != null && HashPattern.IsMatch(hash);
    }
}
