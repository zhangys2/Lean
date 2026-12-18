using System.Text.Json;

namespace WLStyle.Studio.Editor;

/// <summary>
/// The recovery record of one in-flight rename, at <c>.studio/rename.json</c>. Equal bytes do not
/// prove that two files are the same strategy and a half-finished rename must never look like a
/// live strategy, so a rename writes and syncs this record after all checks and before the first
/// move, then moves the leftover aside, the source and the settings, syncs all four directories
/// of the rename (source and settings, old and new path) and only then deletes the record. Every
/// operation that takes the workspace lock first finishes a pending rename
/// (<see cref="FinishPending"/>), so no run, save or create can slip between the two moves and
/// fork the settings id. Finishing completes only steps whose file is still at the old path with
/// the recorded hash and whose target is free; when the state does not match the record, nothing
/// is changed, the record is moved to a unique dot-name and the mismatch is reported in the log —
/// a broken record never blocks the workspace. When finishing fails (an I/O error or a link) the
/// record stays, and <see cref="FinishPending"/> returns it so operations that name the record's
/// old or new path can be refused with a 409 "rename-pending" instead of touching a half-moved
/// strategy.
/// </summary>
internal static class WorkspaceRenameRecord
{
    public const string RecordFileName = "rename.json";
    public const long MaxRecordBytes = 4_096;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    [ThreadStatic]
    private static bool _finishing;

    /// <summary>
    /// Test seam: the directory sync, replaceable to observe or fail the sync order (the four
    /// directories must be synced before the record is deleted). Reset after each test.
    /// </summary>
    internal static Func<string, bool> SyncDirectoryImpl = StudioSettingsStore.SyncDirectory;

    /// <summary>
    /// Syncs the four directories of one rename — the source and the settings, at the old and at
    /// the new path — so every move is durable before the recovery record is deleted. One shared
    /// helper for the success path, the undo path and <see cref="FinishPendingCore"/>: a crash can
    /// never leave the moves unsynced with nothing left to finish them.
    /// </summary>
    internal static void SyncMovedDirectories(StrategyWorkspace workspace, string from, string to)
    {
        SyncDirectoryImpl(Path.GetDirectoryName(FullPath(workspace, from))!);
        SyncDirectoryImpl(Path.GetDirectoryName(FullPath(workspace, to))!);
        SyncDirectoryImpl(Path.GetDirectoryName(
            FullPath(workspace, StudioSettingsStore.SettingsRelativePathFor(from)))!);
        SyncDirectoryImpl(Path.GetDirectoryName(
            FullPath(workspace, StudioSettingsStore.SettingsRelativePathFor(to)))!);
    }

    /// <summary>The on-disk shape of the record.</summary>
    public sealed class Record
    {
        public string From { get; set; } = string.Empty;
        public string To { get; set; } = string.Empty;
        public string SourceHash { get; set; } = string.Empty;
        public string? SettingsHash { get; set; }
    }

    private static string RecordPath(StrategyWorkspace workspace) =>
        Path.Combine(workspace.RootPath, StudioSettingsStore.StudioDirectory, RecordFileName);

    /// <summary>Writes and syncs the record atomically, before the first move of a rename.</summary>
    public static void Write(StrategyWorkspace workspace, string from, string to,
        string sourceHash, string? settingsHash)
    {
        var record = new Record { From = from, To = to, SourceHash = sourceHash, SettingsHash = settingsHash };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record, Json);
        var fullPath = RecordPath(workspace);
        var directory = Path.GetDirectoryName(fullPath)!;
        StrategyWorkspace.EnsureNoLinksAbsolute(directory, allowMissing: true);
        WorkspaceFileSystem.CreateDirectory(directory);
        StrategyWorkspace.EnsureNoLinksAbsolute(directory, allowMissing: false);
        var tempPath = Path.Combine(directory, "." + RecordFileName + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            StrategyWorkspace.EnsureNoLinksAbsolute(tempPath, allowMissing: true);
            using (var stream = WorkspaceFileSystem.CreateNewWrite(tempPath))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            StrategyWorkspace.EnsureNoLinksAbsolute(fullPath, allowMissing: true);
            WorkspaceFileSystem.ReplaceFile(tempPath, fullPath);
            StudioSettingsStore.SyncDirectory(directory);
        }
        catch
        {
            StrategyWorkspace.TryDelete(tempPath);
            throw;
        }
    }

    /// <summary>Deletes the record once every file of the rename is in place.</summary>
    public static void Clear(StrategyWorkspace workspace)
    {
        var fullPath = RecordPath(workspace);
        if (!File.Exists(fullPath))
        {
            return;
        }
        StrategyWorkspace.EnsureNoLinksAbsolute(fullPath, allowMissing: false);
        WorkspaceFileSystem.DeleteFile(fullPath);
        StudioSettingsStore.SyncDirectory(Path.GetDirectoryName(fullPath)!);
    }

    /// <summary>
    /// Finishes a pending rename, if one is recorded. Safe against calling itself: nested entry
    /// (the finish moves files directly and never through the lock-taking operations) is a no-op.
    /// Never throws for a broken record — a malformed or mismatched record is set aside and
    /// reported; a move that fails mid-finish leaves the record for the next operation.
    /// Returns the still-pending record when finishing failed and the record could be read back
    /// (so callers can refuse operations that name its old or new path), and null when no record
    /// remains — none existed, the rename finished, or the record was set aside as broken.
    /// </summary>
    public static Record? FinishPending(StrategyWorkspace workspace)
    {
        if (_finishing)
        {
            return null;
        }
        var fullPath = RecordPath(workspace);
        if (!File.Exists(fullPath))
        {
            return null;
        }
        _finishing = true;
        try
        {
            FinishPendingCore(workspace, fullPath);
            return null; // finished, or set aside as broken: no record remains
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                           or EditorPathException or EditorConflictException)
        {
            // A move failed mid-finish: leave the record so the next operation retries it, and
            // hand it to the caller so operations naming its paths can be refused.
            workspace.ReportLog("Finishing a pending rename failed; the record was kept: "
                                + exception.Message);
            return ReadPendingOrNull(workspace, fullPath);
        }
        finally
        {
            _finishing = false;
        }
    }

    /// <summary>
    /// Reads the still-pending record back, link-safe and shape-checked, so a caller can refuse
    /// operations that name its old or new path. Null when the record cannot be read safely (a
    /// link at the record path itself): no path can be named then, and the next finish attempt
    /// keeps reporting the failure in the log.
    /// </summary>
    private static Record? ReadPendingOrNull(StrategyWorkspace workspace, string recordFullPath)
    {
        try
        {
            StrategyWorkspace.EnsureNoLinksAbsolute(recordFullPath, allowMissing: false);
            using var stream = WorkspaceFileSystem.OpenRead(recordFullPath);
            if (stream.Length > MaxRecordBytes)
            {
                return null;
            }
            using var buffer = new MemoryStream((int)stream.Length);
            stream.CopyTo(buffer);
            var record = JsonSerializer.Deserialize<Record>(buffer.ToArray(), Json);
            return IsValid(record) ? record : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                           or EditorPathException or JsonException)
        {
            return null;
        }
    }

    private enum FileState { Absent, Matching, Mismatch }

    private static void FinishPendingCore(StrategyWorkspace workspace, string recordFullPath)
    {
        Record? record;
        try
        {
            StrategyWorkspace.EnsureNoLinksAbsolute(recordFullPath, allowMissing: false);
            using var stream = WorkspaceFileSystem.OpenRead(recordFullPath);
            if (stream.Length > MaxRecordBytes)
            {
                TrySetAside(workspace, recordFullPath, "oversized");
                return;
            }
            using var buffer = new MemoryStream((int)stream.Length);
            stream.CopyTo(buffer);
            record = JsonSerializer.Deserialize<Record>(buffer.ToArray(), Json);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            TrySetAside(workspace, recordFullPath, "unreadable: " + exception.Message);
            return;
        }
        if (!IsValid(record))
        {
            TrySetAside(workspace, recordFullPath, "malformed");
            return;
        }

        var fromFull = FullPath(workspace, record!.From);
        var toFull = FullPath(workspace, record.To);
        var fromSettingsFull = FullPath(workspace, StudioSettingsStore.SettingsRelativePathFor(record.From));
        var toSettingsFull = FullPath(workspace, StudioSettingsStore.SettingsRelativePathFor(record.To));

        var sourceFrom = StateOf(fromFull, record.SourceHash);
        var sourceTo = StateOf(toFull, record.SourceHash);
        var settingsFrom = record.SettingsHash != null
            ? StateOf(fromSettingsFull, record.SettingsHash)
            : FileState.Absent;
        var settingsTo = record.SettingsHash != null
            ? StateOf(toSettingsFull, record.SettingsHash)
            : File.Exists(toSettingsFull) ? FileState.Mismatch : FileState.Absent;

        var sourcePending = sourceFrom == FileState.Matching;
        // A state that no step of this rename can produce is broken: nothing is changed and the
        // record is set aside. One exception per the leftover rule: while the source and the
        // settings are both still at the old path, ANY settings file at the new path is a
        // leftover — even with bytes equal to the recorded hash — and is moved aside below
        // instead of breaking the record.
        var broken =
            sourceFrom == FileState.Mismatch || sourceTo == FileState.Mismatch
            || (sourceFrom == FileState.Absent) == (sourceTo == FileState.Absent)
            || (record.SettingsHash != null && settingsFrom == FileState.Mismatch)
            || (record.SettingsHash != null && settingsFrom == FileState.Absent
                && (settingsTo != FileState.Matching || sourcePending))
            || (record.SettingsHash != null && settingsFrom == FileState.Matching
                && settingsTo == FileState.Matching && !sourcePending)
            || (record.SettingsHash == null && File.Exists(fromSettingsFull))
            || (!sourcePending && settingsTo == FileState.Mismatch)
            || (!sourcePending && record.SettingsHash == null && File.Exists(toSettingsFull));
        if (broken)
        {
            // The state does not match the record: change nothing, set the record aside, report.
            TrySetAside(workspace, recordFullPath, "state does not match the record");
            return;
        }

        if (sourcePending)
        {
            // The target source is still absent, so any settings file at the target path is a
            // leftover (the rename's own settings cannot be there yet) — even one with bytes
            // equal to the recorded hash: equal bytes do not prove identity. Move it aside,
            // without loss, exactly as the interrupted flow would have before moving the source.
            if (File.Exists(toSettingsFull))
            {
                StrategyWorkspace.EnsureNoLinksAbsolute(toSettingsFull, allowMissing: false);
                StudioSettingsStore.MoveAsideFile(toSettingsFull);
            }
            var directory = Path.GetDirectoryName(toFull)!;
            StrategyWorkspace.EnsureNoLinksAbsolute(directory, allowMissing: true);
            WorkspaceFileSystem.CreateDirectory(directory);
            StrategyWorkspace.EnsureNoLinksAbsolute(directory, allowMissing: false);
            StrategyWorkspace.EnsureNoLinksAbsolute(fromFull, allowMissing: false);
            WorkspaceFileSystem.MoveNoReplace(fromFull, toFull);
            StudioSettingsStore.SyncDirectory(Path.GetDirectoryName(fromFull)!);
            StudioSettingsStore.SyncDirectory(directory);
        }
        if (record.SettingsHash != null && settingsFrom == FileState.Matching
            && !File.Exists(toSettingsFull))
        {
            var directory = Path.GetDirectoryName(toSettingsFull)!;
            StrategyWorkspace.EnsureNoLinksAbsolute(directory, allowMissing: true);
            WorkspaceFileSystem.CreateDirectory(directory);
            StrategyWorkspace.EnsureNoLinksAbsolute(directory, allowMissing: false);
            StrategyWorkspace.EnsureNoLinksAbsolute(fromSettingsFull, allowMissing: false);
            WorkspaceFileSystem.MoveNoReplace(fromSettingsFull, toSettingsFull);
            StudioSettingsStore.SyncDirectory(Path.GetDirectoryName(fromSettingsFull)!);
            StudioSettingsStore.SyncDirectory(directory);
        }
        // Every move is durable before the record is deleted: sync all four directories of the
        // rename (source and settings, old and new path), then clear the record.
        SyncMovedDirectories(workspace, record.From, record.To);
        Clear(workspace);
    }

    /// <summary>Absent, or present with the recorded hash (Matching) / a different hash (Mismatch).</summary>
    private static FileState StateOf(string fullPath, string expectedHash)
    {
        if (!File.Exists(fullPath))
        {
            return FileState.Absent;
        }
        StrategyWorkspace.EnsureNoLinksAbsolute(fullPath, allowMissing: false);
        return string.Equals(ComputeFileHash(fullPath), expectedHash, StringComparison.OrdinalIgnoreCase)
            ? FileState.Matching
            : FileState.Mismatch;
    }

    private static bool IsValid(Record? record) =>
        record != null
        && IsValidRelativePath(record.From)
        && IsValidRelativePath(record.To)
        && !string.Equals(record.From, record.To, StringComparison.Ordinal)
        && IsHash(record.SourceHash)
        && (record.SettingsHash == null || IsHash(record.SettingsHash));

    private static bool IsValidRelativePath(string path) =>
        !string.IsNullOrWhiteSpace(path) && !path.StartsWith('/') && !Path.IsPathRooted(path)
        && !path.Any(character => character < 0x20 || character == '\\')
        && path.Split('/').All(segment => segment.Length > 0 && segment is not "." and not ".."
            && !segment.StartsWith('.'));

    private static bool IsHash(string hash) =>
        hash.Length == 64 && hash.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');

    private static string FullPath(StrategyWorkspace workspace, string relative)
    {
        var fullPath = Path.GetFullPath(Path.Combine(workspace.RootPath, Path.Combine(relative.Split('/'))));
        var check = Path.GetRelativePath(workspace.RootPath, fullPath);
        if (check.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(check))
        {
            throw new EditorPathException($"Path escapes the workspace: '{relative}'.");
        }
        return fullPath;
    }

    /// <summary>Moves a broken record to a unique dot-name and reports it in the log.</summary>
    private static void TrySetAside(StrategyWorkspace workspace, string recordFullPath, string why)
    {
        try
        {
            var directory = Path.GetDirectoryName(recordFullPath)!;
            var asidePath = Path.Combine(directory,
                ".rename-" + Guid.NewGuid().ToString("N") + "-broken.json");
            StrategyWorkspace.EnsureNoLinksAbsolute(asidePath, allowMissing: true);
            WorkspaceFileSystem.MoveNoReplace(recordFullPath, asidePath);
            StudioSettingsStore.SyncDirectory(directory);
            workspace.ReportLog($"A pending rename record did not match the workspace state ({why}); " +
                                $"it was moved aside to '{Path.GetFileName(asidePath)}' and nothing was changed.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or EditorPathException)
        {
            workspace.ReportLog("A pending rename record could not be moved aside: " + exception.Message);
        }
    }

    private static string ComputeFileHash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sha = System.Security.Cryptography.SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }
}
