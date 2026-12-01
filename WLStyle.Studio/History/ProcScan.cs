namespace QuantConnect.WLStyle.Studio.History;

internal enum ProcScanStatus
{
    Clear,
    Active,
    Incomplete
}

internal sealed record ProcScanResult(ProcScanStatus Status, string Reason, int Inspected, int Uninspectable);

/// <summary>
/// Best-effort evidence that no process is using a run: every inspectable process's cwd and
/// every <c>/proc/&lt;pid&gt;/fd</c> link is compared with the exact run directory and every path
/// beneath it. A scan that cannot read something it should be able to read is incomplete, and an
/// incomplete scan is never reported as clear. Processes whose cwd the kernel refuses to show
/// this user (EACCES/EPERM: other users, or non-dumpable processes) are counted as uninspectable;
/// see the history README. No scan can exclude a writer that opens the run after it finishes.
/// </summary>
internal static class ProcScan
{
    internal const int MaxProcesses = 65536;
    internal const int MaxDescriptorsPerProcess = 65536;
    private const string DeletedSuffix = " (deleted)";

    /// <summary>Test seam: the directory standing in for /proc.</summary>
    internal static string ProcRoot { get; set; } = "/proc";

    /// <summary>Test seam: link count for a <c>/proc/.../fd/N</c> path; null means the lookup failed.</summary>
    internal static Func<string, uint?> LinkCount { get; set; } = NativeRunFs.TryLinkCount;

    public static ProcScanResult Scan(string canonicalRunDirectory)
    {
        if (!OperatingSystem.IsLinux())
        {
            return new ProcScanResult(ProcScanStatus.Incomplete, "no /proc on this platform", 0, 0);
        }
        var run = canonicalRunDirectory.TrimEnd('/');
        var self = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        List<string> pids;
        try
        {
            pids = new List<string>();
            foreach (var entry in Directory.EnumerateDirectories(ProcRoot))
            {
                var name = Path.GetFileName(entry);
                if (name.Length == 0 || !name.All(char.IsAsciiDigit))
                {
                    continue;
                }
                if (pids.Count >= MaxProcesses)
                {
                    return new ProcScanResult(ProcScanStatus.Incomplete, "process count exceeds the scan budget", 0, 0);
                }
                pids.Add(name);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new ProcScanResult(ProcScanStatus.Incomplete, "the process table is unreadable", 0, 0);
        }

        var inspected = 0;
        var uninspectable = 0;
        foreach (var pid in pids)
        {
            // Studio's own descriptors are short-lived readers, never run writers.
            if (pid == self && ProcRoot == "/proc")
            {
                continue;
            }
            var processDirectory = Path.Combine(ProcRoot, pid);
            var cwdPath = Path.Combine(processDirectory, "cwd");
            var cwd = NativeRunFs.ReadLink(cwdPath, out var errno);
            if (cwd == null)
            {
                if (errno is NativeRunFs.ENOENT or NativeRunFs.ESRCH)
                {
                    continue;
                }
                if (errno is NativeRunFs.EACCES or NativeRunFs.EPERM)
                {
                    uninspectable++;
                    continue;
                }
                return new ProcScanResult(ProcScanStatus.Incomplete, "a process cwd could not be read", inspected, uninspectable);
            }
            // Pass /proc/<pid>/cwd so a " (deleted)" target can be link-counted (O_PATH open).
            switch (Classify(cwd, run, cwdPath))
            {
                case MatchKind.Active:
                    return new ProcScanResult(ProcScanStatus.Active,
                        "a process has its working directory in the run", inspected, uninspectable);
                case MatchKind.Incomplete:
                    return new ProcScanResult(ProcScanStatus.Incomplete,
                        "a process cwd ending in (deleted) could not be classified", inspected, uninspectable);
            }

            var descriptors = Path.Combine(processDirectory, "fd");
            try
            {
                var count = 0;
                foreach (var descriptor in Directory.EnumerateFileSystemEntries(descriptors))
                {
                    if (++count > MaxDescriptorsPerProcess)
                    {
                        return new ProcScanResult(ProcScanStatus.Incomplete, "a process exceeds the descriptor scan budget", inspected, uninspectable);
                    }
                    var target = NativeRunFs.ReadLink(descriptor, out var fdErrno);
                    if (target == null)
                    {
                        if (fdErrno is NativeRunFs.ENOENT or NativeRunFs.ESRCH)
                        {
                            continue;
                        }
                        return new ProcScanResult(ProcScanStatus.Incomplete, "a process descriptor could not be read", inspected, uninspectable);
                    }
                    switch (Classify(target, run, descriptor))
                    {
                        case MatchKind.Active:
                            return new ProcScanResult(ProcScanStatus.Active,
                                "a process holds an open handle in the run", inspected, uninspectable);
                        case MatchKind.Incomplete:
                            return new ProcScanResult(ProcScanStatus.Incomplete,
                                "a process descriptor ending in (deleted) could not be classified",
                                inspected, uninspectable);
                    }
                }
            }
            catch (DirectoryNotFoundException)
            {
                continue;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return new ProcScanResult(ProcScanStatus.Incomplete, "a process descriptor table could not be read", inspected, uninspectable);
            }
            inspected++;
        }
        return new ProcScanResult(ProcScanStatus.Clear, null, inspected, uninspectable);
    }

    private enum MatchKind
    {
        None,
        Active,
        Incomplete
    }

    /// <summary>
    /// Live paths: the run directory itself or a separator-delimited descendant. Kernel
    /// <c> (deleted)</c> suffixes mark unlinked inodes (indexers often retain those); a live file
    /// or directory may also be named with that suffix. Distinguish via the open
    /// <c>/proc/.../fd/N</c> or <c>/proc/.../cwd</c> link count (<c>st_nlink == 0</c> ⇒ unlinked).
    /// A failed link-count lookup fails closed as incomplete.
    /// </summary>
    internal static bool Matches(string target, string run, string procPath = null) =>
        Classify(target, run, procPath) == MatchKind.Active;

    private static MatchKind Classify(string target, string run, string procPath)
    {
        if (!target.StartsWith('/'))
        {
            return MatchKind.None;
        }
        if (target.EndsWith(DeletedSuffix, StringComparison.Ordinal))
        {
            var stripped = target[..^DeletedSuffix.Length];
            // Holding the run directory itself always counts, linked or unlinked.
            if (string.Equals(stripped, run, StringComparison.Ordinal))
            {
                return MatchKind.Active;
            }
            var underRun = stripped.StartsWith(run + "/", StringComparison.Ordinal)
                           || target.StartsWith(run + "/", StringComparison.Ordinal);
            if (!underRun)
            {
                return MatchKind.None;
            }
            if (procPath == null)
            {
                return MatchKind.Incomplete;
            }
            var links = LinkCount(procPath);
            if (links == null)
            {
                // /proc race or unreadable fd: refuse rather than treat as clear.
                return MatchKind.Incomplete;
            }
            if (links == 0)
            {
                // Truly unlinked descendant (e.g. localsearch on a removed child).
                return MatchKind.None;
            }
            // Live open file whose name ends with the suffix.
            return MatchKind.Active;
        }
        return string.Equals(target, run, StringComparison.Ordinal)
               || target.StartsWith(run + "/", StringComparison.Ordinal)
            ? MatchKind.Active
            : MatchKind.None;
    }
}
