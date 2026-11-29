using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using QuantConnect.WLStyle.Studio.Api;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.ResultImport;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.History;

public sealed class RunActiveException : InvalidOperationException
{
    public RunActiveException(string reason) : base(reason) => Reason = reason;
    public string Reason { get; }
}

public sealed class RunChangedException : InvalidOperationException
{
    public RunChangedException() : base("The run inventory changed after confirmation.") { }
}

/// <summary>
/// Destructive custody of one run: refuse busy runs, serialize per run, rename the whole folder
/// atomically into a same-filesystem trash, then purge that trash in a separate bounded pass.
/// Every mutation boundary is re-verified with no-follow checks.
/// </summary>
public sealed class RunFolderDeleter
{
    public const string OwnershipSentinel = ".run-owned";
    private static readonly HashSet<string> TerminalStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Completed", "Failed", "Canceled", "Cancelled", "Error", "Stopped", "Deleted"
    };
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim>
        Locks = new(StringComparer.Ordinal);

    /// <summary>Test seams. They are invoked only after validation, before the mutation boundary.</summary>
    internal static Action<string> BeforeRenameHook { get; set; }
    internal static Action<string> BeforePurgeHook { get; set; }
    internal static Func<string, bool?> LeaseActive { get; set; }

    public string Validate(RootedPathResolver resolver, StudioRootPaths roots, string id) =>
        HistoryPathGuard.ValidateRun(resolver, roots, id);

    /// <summary>Returns null when the run is inert, otherwise the reason it is busy.</summary>
    public string CheckActive(string runDirectory)
    {
        var manifest = Path.Combine(runDirectory, OwnershipSentinel);
        if (File.Exists(manifest))
        {
            if (ResultFileAccess.IsLink(manifest))
            {
                return "ownership sentinel is a symlink";
            }
            string status;
            try
            {
                if (new FileInfo(manifest).Length > 8192)
                {
                    return "ownership manifest exceeds its size budget";
                }
                using var document = JsonDocument.Parse(File.ReadAllText(manifest));
                status = FindStatus(document.RootElement);
            }
            catch (Exception exception) when (exception is JsonException or IOException
                                              or UnauthorizedAccessException)
            {
                return "ownership manifest is unreadable";
            }
            if (string.IsNullOrEmpty(status) || !TerminalStatuses.Contains(status))
            {
                return "non-terminal run manifest";
            }
        }
        if (LeaseActive?.Invoke(runDirectory) == true)
        {
            return "run held by results-root lease";
        }
        return ProcessInside(runDirectory) ? "process has an open handle in the run" : null;
    }

    public SemaphoreSlim Acquire(string runDirectory)
    {
        var gate = Locks.GetOrAdd(runDirectory, _ => new SemaphoreSlim(1, 1));
        if (!gate.Wait(0))
        {
            throw new RunActiveException("delete already in progress");
        }
        return gate;
    }

    public static void Release(string runDirectory, SemaphoreSlim gate)
    {
        gate.Release();
        Locks.TryRemove(runDirectory, out _);
    }

    /// <summary>One rename(2) on the same filesystem. The run is gone from the list at this point.</summary>
    public string RenameToTrash(string runDirectory, string trash, string id)
    {
        HistoryPathGuard.ValidateRunIdentity(runDirectory, trash);
        var target = Path.Combine(trash, id + "-" + DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffZ",
                                      CultureInfo.InvariantCulture) + "-"
                                  + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant());
        if (Directory.Exists(target))
        {
            throw new IOException("Trash target already exists.");
        }
        BeforeRenameHook?.Invoke(runDirectory);
        // Revalidate after the seam: a swap here must not change what gets renamed.
        HistoryPathGuard.ValidateRunIdentity(runDirectory, trash);
        Directory.Move(runDirectory, target);
        return target;
    }

    /// <summary>Best effort. A doubtful entry stays in the trash and is logged server-side only.</summary>
    public bool Purge(string trashEntry, string trash, ILogger logger)
    {
        try
        {
            Reverify(trashEntry, trash);
            BeforePurgeHook?.Invoke(trashEntry);
            Reverify(trashEntry, trash);

            var files = new List<string>();
            var directories = new List<string>();
            Collect(trashEntry, trash, string.Empty, 0, files, directories);
            foreach (var file in files)
            {
                CheckTarget(file, trash);
                File.Delete(file);
            }
            for (var index = directories.Count - 1; index >= 0; index--)
            {
                CheckTarget(directories[index], trash);
                Directory.Delete(directories[index], recursive: false);
            }
            return true;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException
                                          or IOException
                                          or ResultImportException)
        {
            logger.LogWarning(exception, "Trash purge left an entry in place for later review");
            return false;
        }
    }

    private static void Reverify(string entry, string trash)
    {
        HistoryPathGuard.EnsureNoLinks(trash, entry);
        var relative = Path.GetRelativePath(trash, entry);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || !Directory.Exists(entry))
        {
            throw new UnauthorizedAccessException("The trash entry is no longer a real directory.");
        }
    }

    private static void CheckTarget(string path, string trash)
    {
        HistoryPathGuard.EnsureNoLinks(trash, path);
        if (!ResultFileAccess.IsInside(trash, path))
        {
            throw new UnauthorizedAccessException("A purge target escaped the trash directory.");
        }
    }

    private static void Collect(string directory, string trash, string relative, int depth,
        List<string> files, List<string> directories)
    {
        if (depth > HistoryBounds.MaxFingerprintDepth
            || files.Count + directories.Count > HistoryBounds.MaxFingerprintEntries)
        {
            throw new ResultImportException("Trash entry exceeds the purge budget.");
        }
        directories.Add(directory);
        foreach (var path in Directory.EnumerateFileSystemEntries(directory)
                     .OrderBy(value => value, StringComparer.Ordinal))
        {
            HistoryPathGuard.EnsureNoLinks(trash, path);
            var name = string.IsNullOrEmpty(relative)
                ? Path.GetFileName(path)
                : relative + "/" + Path.GetFileName(path);
            if (Directory.Exists(path))
            {
                Collect(path, trash, name, depth + 1, files, directories);
            }
            else
            {
                files.Add(path);
            }
        }
    }

    private static string FindStatus(JsonElement root)
    {
        foreach (var name in new[] { "status", "Status", "state", "State" })
        {
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value))
            {
                if (value.ValueKind == JsonValueKind.String)
                {
                    return value.GetString();
                }
                if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("Status", out var nested)
                                                          && nested.ValueKind == JsonValueKind.String)
                {
                    return nested.GetString();
                }
            }
        }
        return null;
    }

    private static bool ProcessInside(string runDirectory)
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }
        var prefix = Path.GetFullPath(runDirectory).TrimEnd(Path.DirectorySeparatorChar)
                     + Path.DirectorySeparatorChar;
        try
        {
            var processes = Directory.EnumerateDirectories("/proc")
                .Where(path => Path.GetFileName(path).All(char.IsDigit))
                .Take(2048)
                .ToArray();
            foreach (var process in processes)
            {
                try
                {
                    var cwd = new DirectoryInfo(Path.Combine(process, "cwd")).LinkTarget;
                    if (cwd != null && Path.GetFullPath(cwd).StartsWith(prefix, StringComparison.Ordinal))
                    {
                        return true;
                    }
                    var handles = Directory.EnumerateFileSystemEntries(Path.Combine(process, "fd"))
                        .Take(64);
                    foreach (var handle in handles)
                    {
                        var target = new FileInfo(handle).LinkTarget;
                        if (target != null && Path.GetFullPath(target).StartsWith(prefix, StringComparison.Ordinal))
                        {
                            return true;
                        }
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // Process churn is expected; this scan is best-effort, never fatal.
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // No /proc access: fall back to the manifest decision above.
        }
        return false;
    }
}
