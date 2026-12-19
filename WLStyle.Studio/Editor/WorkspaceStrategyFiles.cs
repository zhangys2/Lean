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
/// check-then-write). Every operation first finishes a pending rename recorded at
/// .studio/rename.json (see <see cref="WorkspaceRenameRecord"/>), so no run, save or create can
/// slip between the two moves of a rename and fork the settings id. Rename and delete are refused
/// while a compile is running; the compile's post-build aggregate re-check independently discards
/// any build whose sources moved mid-build.
///
/// Two-file operations define their order so a failure between the moves loses neither file and
/// the leftover state is recoverable:
/// - rename checks everything before moving anything (compile idle, source exists, source hash,
///   different target, target source absent), writes and syncs the recovery record, then moves a
///   leftover settings file at the target aside, the source, and the settings, and deletes the
///   record; a plain move failure is undone in the same call where possible, a crash leaves the
///   record for the next operation;
/// - delete writes origin.json (with content hashes) first, then moves the source, then the
///   settings; restore checks both targets and compares hashes before moving either file, so a
///   refusal leaves the trash entry complete — while the entry's source is still in the entry any
///   file at the target is a 409, even with equal bytes.
/// A settings file whose source does not exist is a leftover: New, Clone, Rename and Restore to
/// that path never inherit it — it is moved aside, without loss, to a unique dot-name the
/// settings API never reads (restoring the trash entry it belongs to uses it only when the
/// entry's own settings file is gone and the hash matches).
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

    /// <summary>
    /// Test seam: thrown from <see cref="FaultSeam"/> to simulate a process crash at a move
    /// step — the operation stops immediately, without the undo a plain failure gets, leaving
    /// the recovery record for the next operation.
    /// </summary>
    internal sealed class SimulatedCrashException : Exception
    {
        public SimulatedCrashException(string point) : base("Simulated crash at " + point + ".") { }
    }

    private void Fault(string point)
    {
        if (FaultSeam?.Invoke(point) == true)
        {
            throw new IOException("Injected failure at " + point + ".");
        }
    }

    /// <summary>
    /// Clones a workspace strategy file: the strategy class declared in that file (found from the
    /// scoped snapshot: the file plus shared/**) is renamed to match the target file name —
    /// exactly the tokens whose symbol is the class, verified by recompiling the renamed text in
    /// memory — created no-replace, and the settings are copied under a new id. A strategy whose
    /// partial parts span several files cannot be cloned into one file and is refused rather than
    /// copied broken.
    /// </summary>
    public SourceFileDto CloneFromWorkspace(string fromPath, string toPath)
    {
        lock (_workspace.Gate)
        {
            var pending = _workspace.FinishPendingRename();
            _workspace.RefuseIfRenamePending(pending, fromPath);
            _workspace.RefuseIfRenamePending(pending, toPath);
            var snapshot = _workspace.SnapshotScoped(fromPath);
            var className = StrategySourceEditor.ClassNameForPath(toPath);
            if (!StrategySourceEditor.IsValidClassName(className))
            {
                throw new EditorValidationException(
                    $"'{className}' is not a valid C# class name (identifier, not a keyword).");
            }
            var references = StrategySemantics.AnalysisReferences(_compile.RunAssemblyReferences);
            // The clone analysis parses with the Release configuration symbols a workspace run
            // build uses, so what the clone verifies is what a run would compile.
            var renamed = StrategySourceEditor.RenameStrategyClass(snapshot, fromPath, className,
                    references, out var reason, WorkspaceBuildIdentity.Configuration)
                ?? throw new EditorValidationException(
                    $"The strategy class in '{fromPath}' could not be renamed to '{className}': {reason}.");
            return Clone(fromPath, toPath, renamed);
        }
    }

    /// <summary>
    /// Creates a brand-new source file; an existing target is a conflict. A leftover settings
    /// file at the target (settings exist, source does not) is moved aside by the workspace's
    /// create path, without loss, so the new file never inherits it.
    /// </summary>
    public SourceFileDto CreateNew(string path, string text)
    {
        lock (_workspace.Gate)
        {
            _workspace.FinishPendingRename();
            return _workspace.CreateNew(path, text);
        }
    }

    /// <summary>
    /// Clones a workspace strategy: the renamed source text is created at the target (no-replace)
    /// and the source's settings are copied under a new id. A corrupt source settings file
    /// refuses the clone rather than silently dropping the settings. A leftover settings file at
    /// the target (settings exist, source does not) is moved aside by the create, without loss,
    /// so the copy never inherits it; an existing target source is a conflict. When the copy
    /// fails after the create, the half-made copy is removed so nothing is left behind.
    /// </summary>
    public SourceFileDto Clone(string fromPath, string toPath, string newText)
    {
        lock (_workspace.Gate)
        {
            var pending = _workspace.FinishPendingRename();
            _workspace.RefuseIfRenamePending(pending, fromPath);
            _workspace.RefuseIfRenamePending(pending, toPath);
            var snapshot = _settings.Read(fromPath);
            if (snapshot.Corrupt)
            {
                throw new EditorValidationException(
                    $"Settings for '{fromPath}' are corrupt; repair them before cloning.");
            }
            var created = _workspace.CreateNew(toPath, newText);
            try
            {
                Fault("after-create");
                if (snapshot.Exists)
                {
                    // The target settings file is absent (any leftover was moved aside by the
                    // create), so the store mints a new id for the copy.
                    var target = _settings.Read(toPath);
                    _settings.Write(toPath, target.Revision, snapshot.Settings);
                }
                return created;
            }
            catch
            {
                // No half-made copy may remain; the moved-aside leftover is preserved.
                StrategyWorkspace.TryDelete(FullPath(toPath));
                throw;
            }
        }
    }

    /// <summary>
    /// Renames/moves a strategy, keeping the settings id. Everything is checked before anything
    /// moves: no compile running, the source exists and matches the expected hash (a missing
    /// source is a 404), the target differs from the source (same path: 400, nothing touched),
    /// and the target source is absent. Then a recovery record is written and synced at
    /// .studio/rename.json (from, to, source hash, settings hash or null) BEFORE the first move;
    /// the leftover settings at the target are moved aside, the source moves, the settings move,
    /// all four directories of the rename (source and settings, old and new path) are synced, and
    /// only then is the record deleted — in the success path, in the undo path of a plain
    /// failure, and in the finish of an interrupted rename alike. Every operation that takes the
    /// workspace lock finishes a pending record first, so an interrupted rename is completed by
    /// the next operation of any kind — a retry of this rename itself finds the source gone and
    /// is a 404. When finishing fails (an I/O error or a link) the record stays and operations
    /// that name its old or new path are refused with a 409 "rename-pending". A move that fails
    /// without a crash is undone in the same call where possible; otherwise the record is left
    /// for the next operation.
    /// </summary>
    public void Rename(string fromPath, string toPath, string expectedSourceHash)
    {
        lock (_workspace.Gate)
        {
            var pending = _workspace.FinishPendingRename();
            _workspace.RefuseIfRenamePending(pending, fromPath);
            _workspace.RefuseIfRenamePending(pending, toPath);
            EnsureNoCompileRunning();
            var fromFull = ResolveTarget(fromPath); // path shape, containment, extension, links
            var toFull = ResolveTarget(toPath);
            if (string.Equals(fromPath, toPath, StringComparison.Ordinal))
            {
                throw new EditorValidationException(
                    $"'{toPath}' is the same path as '{fromPath}'; nothing was moved.");
            }
            var source = _workspace.Read(fromPath); // 404 when the source does not exist
            if (!SourceHash.Matches(expectedSourceHash ?? string.Empty, source.SourceHash))
            {
                throw new EditorConflictException(
                    $"Source file '{fromPath}' changed since it was read.", source.SourceHash);
            }
            if (File.Exists(toFull))
            {
                throw new EditorConflictException($"Source file '{toPath}' already exists.",
                    ComputeFileHash(toFull));
            }
            var fromSettingsFull = FullPath(_settings.SettingsRelativePath(fromPath));
            var toSettingsFull = FullPath(_settings.SettingsRelativePath(toPath));
            var hasSettings = File.Exists(fromSettingsFull);
            string? settingsHash = null;
            if (hasSettings)
            {
                StrategyWorkspace.EnsureNoLinksAbsolute(fromSettingsFull, allowMissing: false);
                settingsHash = ComputeFileHash(fromSettingsFull);
            }
            if (File.Exists(toSettingsFull))
            {
                // The target source is absent (checked above), so these settings are a leftover.
                StrategyWorkspace.EnsureNoLinksAbsolute(toSettingsFull, allowMissing: false);
            }

            // The recovery record comes first, so every intermediate state is recoverable.
            WorkspaceRenameRecord.Write(_workspace, fromPath, toPath, source.SourceHash, settingsHash);
            var sourceMoved = false;
            var settingsMoved = false;
            string? asidePath = null;
            try
            {
                Fault("after-record");
                if (File.Exists(toSettingsFull))
                {
                    asidePath = StudioSettingsStore.MoveAsideFile(toSettingsFull);
                }
                Fault("after-leftover");

                var directory = Path.GetDirectoryName(toFull)!;
                StrategyWorkspace.EnsureNoLinksAbsolute(directory, allowMissing: true);
                WorkspaceFileSystem.CreateDirectory(directory);
                StrategyWorkspace.EnsureNoLinksAbsolute(directory, allowMissing: false);
                StrategyWorkspace.EnsureNoLinksAbsolute(fromFull, allowMissing: false);
                Fault("source-move");
                WorkspaceFileSystem.MoveNoReplace(fromFull, toFull);
                sourceMoved = true;
                Fault("after-source");

                if (hasSettings)
                {
                    var settingsDirectory = Path.GetDirectoryName(toSettingsFull)!;
                    StrategyWorkspace.EnsureNoLinksAbsolute(settingsDirectory, allowMissing: true);
                    WorkspaceFileSystem.CreateDirectory(settingsDirectory);
                    StrategyWorkspace.EnsureNoLinksAbsolute(settingsDirectory, allowMissing: false);
                    WorkspaceFileSystem.MoveNoReplace(fromSettingsFull, toSettingsFull);
                    settingsMoved = true;
                    StudioSettingsStore.SyncDirectory(Path.GetDirectoryName(fromSettingsFull)!);
                }
                Fault("after-settings");

                // Every move is durable before the record is deleted: sync all four directories
                // of the rename (source and settings, old and new path), then clear the record.
                WorkspaceRenameRecord.SyncMovedDirectories(_workspace, fromPath, toPath);
                WorkspaceRenameRecord.Clear(_workspace);
            }
            catch (SimulatedCrashException)
            {
                // A crash stops here: the record stays for the next operation to finish.
                throw;
            }
            catch
            {
                // A plain failure is undone in the same call where possible; when the undo
                // itself fails, the record is left for the next operation to finish.
                var undone = true;
                try
                {
                    if (settingsMoved)
                    {
                        WorkspaceFileSystem.MoveNoReplace(toSettingsFull, fromSettingsFull);
                        settingsMoved = false;
                    }
                    if (sourceMoved)
                    {
                        WorkspaceFileSystem.MoveNoReplace(toFull, fromFull);
                        sourceMoved = false;
                    }
                    if (asidePath != null)
                    {
                        WorkspaceFileSystem.MoveNoReplace(asidePath, toSettingsFull);
                        asidePath = null;
                    }
                }
                catch (Exception exception) when (exception is IOException or EditorConflictException
                                                   or EditorPathException or UnauthorizedAccessException)
                {
                    undone = false;
                }
                if (undone)
                {
                    // The moves are back at the old paths: sync all four directories before the
                    // record is deleted, exactly as the success path does.
                    WorkspaceRenameRecord.SyncMovedDirectories(_workspace, fromPath, toPath);
                    WorkspaceRenameRecord.Clear(_workspace);
                }
                throw;
            }
        }
    }

    /// <summary>
    /// Deletes a strategy into the trash: origin.json (with content hashes) is written first,
    /// then the source moves, then the settings. Nothing is deleted permanently.
    /// </summary>
    public string Delete(string path, string expectedSourceHash)
    {
        lock (_workspace.Gate)
        {
            var pending = _workspace.FinishPendingRename();
            _workspace.RefuseIfRenamePending(pending, path);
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
            _workspace.FinishPendingRename();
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
    /// trash entry complete. While the entry's own source is still in the entry, ANY file at the
    /// target is a 409 — even with equal bytes; only an entry whose own source is already gone may
    /// accept an identical file at the target. Target settings are a leftover whenever the target
    /// source is absent (also when the entry had no settings): they are used only when the entry
    /// records settings, its settings file is gone and the hash matches; otherwise they are moved
    /// aside without loss. The entry is removed only when every file is back.
    /// </summary>
    public string RestoreTrash(string entryId, string? targetPath)
    {
        if (string.IsNullOrEmpty(entryId) || !TrashIdPattern.IsMatch(entryId))
        {
            throw new EditorPathException("A valid trash entry id is required.");
        }
        lock (_workspace.Gate)
        {
            var pending = _workspace.FinishPendingRename();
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
            _workspace.RefuseIfRenamePending(pending, target);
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
                    // The entry's own source is still in the entry: any file at the target is a
                    // conflict, even with equal bytes — equal bytes do not prove identity.
                    StrategyWorkspace.EnsureNoLinksAbsolute(targetFull, allowMissing: false);
                    throw new EditorConflictException("The restore target already exists.",
                        ComputeFileHash(targetFull));
                }
                EnsureCanAddFile(new FileInfo(entrySource).Length, targetFull);
                moveSource = true;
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

            // The target settings are a leftover whenever the target source is absent — also when
            // the entry had no settings. They are used only when the entry records settings, its
            // own settings file is gone, and the hash matches; otherwise they are moved aside.
            var moveSettings = false;
            var asideLeftover = false;
            var targetSourceAbsent = !File.Exists(targetFull);
            if (origin.SettingsPath != null)
            {
                if (File.Exists(entrySettings))
                {
                    StrategyWorkspace.EnsureNoLinksAbsolute(entrySettings, allowMissing: false);
                    VerifyHash(entrySettings, origin.SettingsHash ?? string.Empty, entryId);
                    if (File.Exists(settingsTarget))
                    {
                        StrategyWorkspace.EnsureNoLinksAbsolute(settingsTarget, allowMissing: false);
                        if (targetSourceAbsent)
                        {
                            // A leftover that is not provably the entry's own (its settings file
                            // is still in the entry): move it aside, without loss; the entry's
                            // own settings move in below.
                            asideLeftover = true;
                        }
                        else
                        {
                            throw new EditorConflictException("The restore target already exists.",
                                ComputeFileHash(settingsTarget));
                        }
                    }
                    moveSettings = true; // the target is free now, or free after the aside
                }
                else
                {
                    // The entry's settings file is gone: they must already be back at the target
                    // with the recorded bytes — the one case that uses the files in place.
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
            else if (File.Exists(settingsTarget))
            {
                // The entry had no settings: any file at the target settings path is foreign.
                StrategyWorkspace.EnsureNoLinksAbsolute(settingsTarget, allowMissing: false);
                if (targetSourceAbsent)
                {
                    asideLeftover = true;
                }
                // At a live target (the entry's source is already back, byte-identical) they are
                // that strategy's live settings and stay.
            }

            // Phase 2: only now move anything.
            if (asideLeftover)
            {
                StrategyWorkspace.EnsureNoLinksAbsolute(settingsTarget, allowMissing: false);
                StudioSettingsStore.MoveAsideFile(settingsTarget);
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
