using System.Text.Json;

namespace WLStyle.Studio.Editor;

/// <summary>
/// The recovery record of one in-flight rename, at <c>.studio/rename.json</c>. Equal bytes do not
/// prove that two files are the same strategy and a half-finished rename must never look like a
/// live strategy, so a rename writes and syncs this record after all checks and before the first
/// move, then moves the leftover aside, the source and the settings, syncs the directories of the
/// rename (source and settings, old and new path, plus the target ancestors) and only then deletes
/// the record. Every operation that takes the workspace lock first finishes a pending rename
/// (<see cref="FinishPending"/>), so no run, save or create can slip between the two moves and
/// fork the settings id. Finishing completes only steps whose file is still at the old path with
/// the recorded hash and whose target is free; when the state does not match the record, nothing
/// is changed, the record is moved to a unique dot-name and the mismatch is reported in the log —
/// a broken record never blocks the workspace. When finishing fails (an I/O error or a link) the
/// record stays, and <see cref="FinishPending"/> reports the rename as pending — with its paths
/// when the record can be read (back), with unknown paths when it cannot: a record still on disk
/// counts as pending even when it cannot be read again — so operations that might name a
/// half-moved path are refused with a 409 "rename-pending" instead of touching it.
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
    /// Syncs the directories of one rename — the source and the settings, at the old and at the
    /// new path — so every move is durable before the recovery record is deleted, plus every
    /// ancestor of the two target directories up to the workspace root: a deep move creates
    /// intermediate parent folders whose own directory entries live in their parents, and only
    /// syncing each parent makes those entries durable. One shared helper for the success path,
    /// the undo path and <see cref="FinishPendingCore"/>: a crash can never leave the moves
    /// unsynced with nothing left to finish them. A sync that reports failure (returns false)
    /// counts as a failure: it throws, so the record is kept and the rename is not treated as
    /// durable. A directory that does not exist is skipped — no move touched it, so it holds no
    /// entry to make durable.
    /// </summary>
    internal static void SyncMovedDirectories(StrategyWorkspace workspace, string from, string to)
    {
        var synced = new HashSet<string>(StringComparer.Ordinal);
        void Sync(string directory)
        {
            if (!Directory.Exists(directory))
            {
                return; // no move touched a directory that does not exist; nothing to make durable
            }
            if (synced.Add(directory) && !SyncDirectoryImpl(directory))
            {
                throw new IOException($"Syncing the directory '{directory}' failed.");
            }
        }

        Sync(Path.GetDirectoryName(FullPath(workspace, from))!);
        Sync(Path.GetDirectoryName(FullPath(workspace, to))!);
        Sync(Path.GetDirectoryName(
            FullPath(workspace, StudioSettingsStore.SettingsRelativePathFor(from)))!);
        Sync(Path.GetDirectoryName(
            FullPath(workspace, StudioSettingsStore.SettingsRelativePathFor(to)))!);
        // Newly created parent folders of the target paths are synced too.
        foreach (var target in new[]
                 {
                     FullPath(workspace, to),
                     FullPath(workspace, StudioSettingsStore.SettingsRelativePathFor(to))
                 })
        {
            var directory = Path.GetDirectoryName(target);
            while (directory != null && directory.Length > workspace.RootPath.Length
                   && directory.StartsWith(workspace.RootPath + Path.DirectorySeparatorChar,
                       StringComparison.Ordinal))
            {
                Sync(directory);
                directory = Path.GetDirectoryName(directory);
            }
            Sync(workspace.RootPath);
        }
    }

    /// <summary>The on-disk shape of the record.</summary>
    public sealed class Record
    {
        public string From { get; set; } = string.Empty;
        public string To { get; set; } = string.Empty;
        public string SourceHash { get; set; } = string.Empty;
        public string? SettingsHash { get; set; }
    }

    /// <summary>
    /// A rename record that is still on disk and could not be finished, so the rename counts as
    /// pending. When the record could be read (back), its old and new path are known and only
    /// operations naming those paths are refused; when it cannot be read again — a link at the
    /// record path, an unreadable or malformed file whose set-aside also failed — the paths are
    /// unknown and no operation may name any path, because any of them could be the half-moved
    /// one. Either way the record on disk counts as pending; it is never treated as absent.
    /// </summary>
    public sealed class PendingRename
    {
        private PendingRename(string? from, string? to)
        {
            From = from;
            To = to;
        }

        public string? From { get; }
        public string? To { get; }

        /// <summary>True when the record was read and its two paths are known.</summary>
        public bool PathsKnown => From is not null && To is not null;

        public static PendingRename Known(Record record) => new(record.From, record.To);

        /// <summary>The record is on disk but could not be read: no path can be named.</summary>
        public static PendingRename Unknown { get; } = new(null, null);
    }

    /// <summary>
    /// Carries the parsed record out of <see cref="FinishPendingCore"/> when a move fails after
    /// the record was read, so <see cref="FinishPending"/> can report the rename as pending with
    /// its known paths even when the record file cannot be read again afterwards.
    /// </summary>
    private sealed class FinishFailedException : Exception
    {
        public FinishFailedException(Record record, Exception inner) : base(inner.Message, inner)
        {
            Record = record;
        }

        public Record Record { get; }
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
    /// Returns the still-pending rename when the record is still on disk after the attempt —
    /// a failed finish, or a set-aside that also failed — with its paths when the record could be
    /// read (back) and with unknown paths when it could not: a record on disk counts as pending
    /// even when it cannot be read again, so callers can refuse operations that might name a
    /// half-moved path. Returns null only when no record remains — none existed, the rename
    /// finished, or the record was set aside as broken.
    /// </summary>
    public static PendingRename? FinishPending(StrategyWorkspace workspace)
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
            // The core finished the rename or set a broken record aside. A record still on disk
            // (a set-aside that failed) counts as pending even when it cannot be read again.
            return StillOnDisk(workspace, fullPath);
        }
        catch (FinishFailedException failed)
        {
            // A move failed after the record was read: the paths are known from the parse, even
            // when the record file cannot be read again now.
            workspace.ReportLog("Finishing a pending rename failed; the record was kept: "
                                + failed.InnerException?.Message);
            return PendingRename.Known(failed.Record);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                           or EditorPathException or EditorConflictException)
        {
            // The record could not even be read or link-checked: leave it so the next operation
            // retries it, and report it as pending with whatever can be read back.
            workspace.ReportLog("Finishing a pending rename failed; the record was kept: "
                                + exception.Message);
            return StillOnDisk(workspace, fullPath);
        }
        finally
        {
            _finishing = false;
        }
    }

    /// <summary>
    /// The record still on disk after a failed finish or a failed set-aside: pending with its
    /// paths when it can be read back link-safe and shape-checked, pending with unknown paths
    /// when it cannot. Null only when no record file remains.
    /// </summary>
    private static PendingRename? StillOnDisk(StrategyWorkspace workspace, string recordFullPath)
    {
        if (!File.Exists(recordFullPath))
        {
            return null;
        }
        var record = ReadPendingOrNull(workspace, recordFullPath);
        return record != null ? PendingRename.Known(record) : PendingRename.Unknown;
    }

    /// <summary>
    /// Reads a still-pending record back, link-safe and shape-checked, so a caller can refuse
    /// operations that name its old or new path. Null when the record cannot be read safely (a
    /// link at the record path itself, an unreadable or malformed file): the paths are unknown
    /// then, and <see cref="StillOnDisk"/> reports the rename as pending with unknown paths
    /// instead — a record on disk counts as pending even when it cannot be read again.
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
        try
        {
            FinishParsedRecord(workspace, record!);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                           or EditorPathException or EditorConflictException)
        {
            // The record was read, so a failure from here on is reported with its known paths
            // even when the record file cannot be read again afterwards.
            throw new FinishFailedException(record!, exception);
        }
    }

    private static void FinishParsedRecord(StrategyWorkspace workspace, Record record)
    {
        var recordFullPath = RecordPath(workspace);
        var fromFull = FullPath(workspace, record.From);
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
        // Every move is durable before the record is deleted: sync the directories of the
        // rename (source and settings, old and new path, plus the target ancestors), then clear
        // the record.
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
