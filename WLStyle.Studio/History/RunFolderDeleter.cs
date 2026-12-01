using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using QuantConnect.WLStyle.Studio.Api;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.ResultImport;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.History;

/// <summary>
/// Destructive custody of one run. A delete is exactly one <c>renameat2(RENAME_NOREPLACE)</c> of
/// the pinned run directory into <c>&lt;results&gt;/.studio-trash/&lt;id&gt;-&lt;utc&gt;-&lt;random&gt;</c>,
/// relative to opened handles of the results root and the trash. Studio never purges, copies or
/// recursively removes anything: the trash is kept until an operator empties it by hand.
///
/// Both steps run under the per-run gate and re-establish eligibility, the whole-run fingerprint
/// and process activity. The final identity check is immediately before the rename, and the moved
/// object is verified afterwards.
/// </summary>
public sealed class RunFolderDeleter
{
    public const string TrashName = ".studio-trash";

    /// <summary>Test seams; production never sets them.</summary>
    internal static Action<string> BeforeRenameHook { get; set; }
    internal static Action<string> AtRenameBoundaryHook { get; set; }
    /// <summary>Invoked after a successful trash rename with (runPath, trashAbsolutePath).</summary>
    internal static Action<string, string> AfterRenameHook { get; set; }
    internal static Func<string, bool?> LeaseActive { get; set; }
    internal static Func<int> RenameErrnoOverride { get; set; }

    private readonly ResultImporter _importer;
    private readonly StudioRootPaths _roots;
    private readonly ILogger _logger;

    public RunFolderDeleter(ResultImporter importer, StudioRootPaths roots, ILogger logger)
    {
        _importer = importer ?? throw new ArgumentNullException(nameof(importer));
        _roots = roots ?? throw new ArgumentNullException(nameof(roots));
        _logger = logger;
    }

    public DeleteTokenResponse IssueToken(string id, string sessionId = "")
    {
        CheckId(id);
        var root = CanonicalRoot();
        var runPath = root + "/" + id;
        RequireSupportedPlatform();
        using var rootFd = OpenRoot(root);
        using var gate = RunGate.TryAcquire(runPath)
                         ?? throw DeleteRefusedException.Active("a delete of this run is already in progress");
        var snapshot = Inspect(rootFd, id, runPath);
        return DeleteConfirmationStore.ForRoot(root).Issue(id, runPath, snapshot.Fingerprint, sessionId);
    }

    public DeleteResult Delete(string id, string token, string sessionId = "")
    {
        CheckId(id);
        var root = CanonicalRoot();
        var runPath = root + "/" + id;
        var store = DeleteConfirmationStore.ForRoot(root);
        // Unknown, malformed, expired or mismatched tokens are refused before any run I/O.
        var precheck = store.Precheck(token, id, runPath, sessionId);
        if (precheck != null)
        {
            throw new DeleteRefusedException(403, "invalid confirmation token", precheck);
        }
        RequireSupportedPlatform();
        using var rootFd = OpenRoot(root);
        using var gate = RunGate.TryAcquire(runPath)
                         ?? throw DeleteRefusedException.Active("a delete of this run is already in progress");

        var snapshot = Inspect(rootFd, id, runPath);
        var verdict = store.Check(token, id, runPath, snapshot.Fingerprint, sessionId);
        if (verdict == "changed")
        {
            throw DeleteRefusedException.Changed("the run changed after it was confirmed");
        }
        if (verdict != null)
        {
            throw new DeleteRefusedException(403, "invalid confirmation token", verdict);
        }
        // Single use from here on: a refusal below needs a fresh confirmation.
        if (!store.Consume(token))
        {
            throw new DeleteRefusedException(403, "invalid confirmation token", "already used");
        }

        using var trash = PrepareTrash(rootFd, snapshot.Run);
        BeforeRenameHook?.Invoke(runPath);
        FsStat current;
        try
        {
            current = NativeRunFs.StatAt(rootFd, id);
        }
        catch (NativeFsException exception) when (exception.Errno == NativeRunFs.ENOENT)
        {
            throw DeleteRefusedException.Changed("the run folder is no longer present");
        }
        if (!current.IsDirectory || !current.SameVersion(snapshot.Run))
        {
            throw DeleteRefusedException.Changed("the run folder was replaced or modified before the move");
        }
        // SameVersion only sees the directory inode/mtime/ctime. An in-place rewrite of a child
        // file leaves those unchanged; re-hash immediately before renameat2.
        var preRename = RunFingerprint.Capture(rootFd, id);
        if (!string.Equals(preRename.Fingerprint, snapshot.Fingerprint, StringComparison.Ordinal)
            || !preRename.Run.SameObject(snapshot.Run))
        {
            throw DeleteRefusedException.Changed("the run changed after it was confirmed");
        }

        var entry = id + "-" + DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture)
                    + "-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        AtRenameBoundaryHook?.Invoke(runPath);
        var errno = RenameErrnoOverride?.Invoke() ?? NativeRunFs.RenameNoReplace(rootFd, id, trash, entry);
        if (errno != 0)
        {
            throw errno switch
            {
                NativeRunFs.EXDEV => DeleteRefusedException.TrashUnavailable(
                    "the trash is on a different filesystem; nothing was moved or copied"),
                NativeRunFs.EBUSY => DeleteRefusedException.TrashUnavailable(
                    "the run is a mount point or busy; nothing was moved"),
                NativeRunFs.ENOENT => DeleteRefusedException.Changed("the run folder is no longer present"),
                _ => DeleteRefusedException.TrashUnavailable("the move into the trash was refused; nothing was moved")
            };
        }
        store.InvalidateRun(id, runPath);
        AfterRenameHook?.Invoke(runPath, root + "/" + TrashName + "/" + entry);

        // Best-effort stale-confirmation: StatAt + Capture share one restore try so a trash StatAt
        // failure does not leave a misleading Path rejected / generic error with the run already moved.
        // Root directory ctime is pinned for Capture because renameat2 updates it.
        RunSnapshot postMove;
        try
        {
            var moved = NativeRunFs.StatAt(trash, entry);
            if (!moved.SameObject(snapshot.Run))
            {
                // Something else was swapped in at the last instant.
                throw new InvalidOperationException("post-move identity mismatch");
            }
            postMove = RunFingerprint.Capture(trash, entry, snapshot.Run);
        }
        catch (Exception exception)
        {
            // An identity mismatch is a content change at the boundary, not a verification failure.
            throw RefuseAfterMove(id, entry, trash, rootFd,
                verification: exception is not InvalidOperationException, exception);
        }
        if (!string.Equals(postMove.Fingerprint, snapshot.Fingerprint, StringComparison.Ordinal)
            || !postMove.Run.SameObject(snapshot.Run))
        {
            throw RefuseAfterMove(id, entry, trash, rootFd, verification: false, null);
        }
        _logger?.LogInformation("Run {RunId} moved to the Studio trash as {Entry}", id, entry);
        return new DeleteResult(id, true, TrashName + "/" + entry);
    }

    /// <summary>
    /// Restore the trash entry under the old name when free; otherwise keep it and name the entry.
    /// Verification failures (StatAt/Capture throw) use different reason text from a real post-move
    /// content mismatch; an identity swap is a content change. Both are still 409 <c>run-changed</c>.
    /// </summary>
    private DeleteRefusedException RefuseAfterMove(
        string id, string entry, Fd trash, Fd rootFd, bool verification, Exception cause)
    {
        var restoreErrno = NativeRunFs.RenameNoReplace(trash, entry, rootFd, id);
        var restored = restoreErrno == 0;
        var kind = verification ? "verification failed" : "content changed";
        if (cause != null)
        {
            _logger?.LogWarning(cause,
                "Run {RunId} post-move {Kind}; restored={Restored}; trash={Entry}",
                id, kind, restored, entry);
        }
        else
        {
            _logger?.LogWarning(
                "Run {RunId} post-move {Kind}; restored={Restored}; trash={Entry}",
                id, kind, restored, entry);
        }
        // A restore ENOENT means the trash entry is gone (not retained); keep "retained" for a
        // rename that failed because the old name is taken.
        var retainedText = restoreErrno == NativeRunFs.ENOENT
            ? "the trash entry is no longer present"
            : $"the moved folder is retained in {TrashName} as {entry}";
        if (verification)
        {
            return DeleteRefusedException.Changed(restored
                ? "post-move verification failed; the moved folder was put back"
                : $"post-move verification failed; {retainedText}");
        }
        return DeleteRefusedException.Changed(restored
            ? "the run changed at the move boundary; the moved folder was put back"
            : $"the run changed at the move boundary; {retainedText}");
    }

    /// <summary>Eligibility, whole-run fingerprint and activity, all under the caller's gate.</summary>
    private RunSnapshot Inspect(Fd rootFd, string id, string runPath)
    {
        FsStat named;
        try
        {
            named = NativeRunFs.StatAt(rootFd, id);
        }
        catch (NativeFsException exception) when (exception.Errno == NativeRunFs.ENOENT)
        {
            throw new ResultNotFoundException($"Result folder '{id}' does not exist.");
        }
        if (named.IsLink)
        {
            throw new UnauthorizedAccessException("A symlinked result folder is not a deletable run.");
        }
        if (!named.IsDirectory)
        {
            throw DeleteRefusedException.NotARun("only folders are runs");
        }
        using (var run = OpenRunDirectory(rootFd, id, named))
        {
            var verdict = RunEligibility.Evaluate(run, id, _importer);
            if (!verdict.Eligible)
            {
                throw verdict.ToException();
            }
        }

        var first = RunFingerprint.Capture(rootFd, id);
        if (!first.Run.SameObject(named))
        {
            throw DeleteRefusedException.Changed("the run folder was replaced during inspection");
        }
        var rootStat = NativeRunFs.Stat(rootFd);
        if (!first.Run.SameDevice(rootStat))
        {
            throw DeleteRefusedException.TrashUnavailable("the run is a mount point on another filesystem");
        }

        var scan = ProcScan.Scan(runPath);
        if (scan.Status == ProcScanStatus.Active)
        {
            throw DeleteRefusedException.Active(scan.Reason);
        }
        if (scan.Status == ProcScanStatus.Incomplete)
        {
            throw DeleteRefusedException.ActiveUnknown(scan.Reason);
        }
        if (scan.Uninspectable > 0)
        {
            _logger?.LogInformation("Process scan for {RunId}: {Uninspectable} process(es) not inspectable by this user",
                id, scan.Uninspectable);
        }
        if (LeaseActive?.Invoke(runPath) == true)
        {
            throw DeleteRefusedException.Active("the run is held by the results-root lease");
        }

        // A write that landed while the activity checks ran changes the inventory.
        var second = RunFingerprint.Capture(rootFd, id);
        if (!string.Equals(first.Fingerprint, second.Fingerprint, StringComparison.Ordinal))
        {
            throw DeleteRefusedException.Changed("the run changed while it was inspected");
        }
        return second;
    }

    private static Fd OpenRunDirectory(Fd rootFd, string id, FsStat expected)
    {
        Fd run;
        try
        {
            run = NativeRunFs.OpenDirectoryAt(rootFd, id);
        }
        catch (NativeFsException exception) when (exception.Errno is NativeRunFs.ELOOP or NativeRunFs.ENOTDIR)
        {
            throw new UnauthorizedAccessException("The run folder was replaced by a link.");
        }
        catch (NativeFsException exception) when (exception.Errno == NativeRunFs.ENOENT)
        {
            throw new ResultNotFoundException($"Result folder '{id}' does not exist.");
        }
        if (!NativeRunFs.Stat(run).SameObject(expected))
        {
            run.Dispose();
            throw DeleteRefusedException.Changed("the run folder was replaced during inspection");
        }
        return run;
    }

    /// <summary>
    /// The trash must be a real, private (no group/other write), user-owned directory directly
    /// inside the results root and on the same filesystem as the run. Anything else is refused.
    /// </summary>
    private static Fd PrepareTrash(Fd rootFd, FsStat run)
    {
        var made = NativeRunFs.MakeDirectoryAt(rootFd, TrashName, Convert.ToUInt32("700", 8));
        if (made != 0 && made != NativeRunFs.EEXIST)
        {
            throw DeleteRefusedException.TrashUnavailable("the trash directory could not be created");
        }
        FsStat stat;
        try
        {
            stat = NativeRunFs.StatAt(rootFd, TrashName);
        }
        catch (NativeFsException)
        {
            throw DeleteRefusedException.TrashUnavailable("the trash directory is unavailable");
        }
        if (!stat.IsDirectory)
        {
            throw DeleteRefusedException.TrashUnavailable("the trash is not a real directory");
        }
        if (stat.Uid != NativeRunFs.EffectiveUid || (stat.Mode & Convert.ToUInt32("022", 8)) != 0)
        {
            throw DeleteRefusedException.TrashUnavailable("the trash directory is not private to this user");
        }
        if (!stat.SameDevice(run))
        {
            throw DeleteRefusedException.TrashUnavailable("the trash is on a different filesystem from the run");
        }
        Fd trash;
        try
        {
            trash = NativeRunFs.OpenDirectoryAt(rootFd, TrashName);
        }
        catch (NativeFsException)
        {
            throw DeleteRefusedException.TrashUnavailable("the trash directory is unavailable");
        }
        if (!NativeRunFs.Stat(trash).SameObject(stat))
        {
            trash.Dispose();
            throw DeleteRefusedException.TrashUnavailable("the trash directory changed while it was opened");
        }
        return trash;
    }

    private static void CheckId(string id)
    {
        if (!ResultsEndpoints.IsSafeId(id))
        {
            throw new UnauthorizedAccessException("A run id must be a single result folder name.");
        }
        if (RunEligibility.IsReservedName(id))
        {
            throw DeleteRefusedException.NotARun("hidden and reserved folders are not runs");
        }
    }

    private static void RequireSupportedPlatform()
    {
        if (!NativeRunFs.Supported)
        {
            throw DeleteRefusedException.TrashUnavailable(
                "delete needs Linux handle-relative renames; it is disabled on this platform");
        }
    }

    private string CanonicalRoot() => RootedPathResolver.Canonicalize(_roots.Results).TrimEnd('/');

    private static Fd OpenRoot(string root)
    {
        try
        {
            return NativeRunFs.OpenDirectory(root);
        }
        catch (NativeFsException)
        {
            throw DeleteRefusedException.TrashUnavailable("the results root cannot be opened");
        }
    }
}
