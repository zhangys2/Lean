using System.Runtime.InteropServices;
using System.Text;
using QuantConnect.WLStyle.Studio.Api;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.ResultImport;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.History;

/// <summary>
/// Pins a run before destructive work: every component is inspected without following links and
/// the real path of an actually opened child is checked to be inside that exact run directory.
/// A pathname check alone is not enough once mutation is allowed.
/// </summary>
public static class HistoryPathGuard
{
    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern nint readlink(string path, byte[] buffer, nuint size);

    public const string TrashName = ".studio-trash";

    public static string CanonicalRoot(StudioRootPaths roots) =>
        RootedPathResolver.Canonicalize(roots.Results);

    public static string ValidateRun(RootedPathResolver resolver, StudioRootPaths roots, string id)
    {
        if (!ResultsEndpoints.IsSafeId(id))
        {
            throw new UnauthorizedAccessException("A run id must be a single result folder name.");
        }
        var root = CanonicalRoot(roots);
        var configured = Path.Combine(roots.Results, id);
        var resolved = resolver.Resolve(StudioRootPaths.NameOfResults, id);
        EnsureNoLinks(root, configured);
        EnsureNoLinks(root, resolved);
        if (!ResultFileAccess.IsInside(root, resolved))
        {
            throw new UnauthorizedAccessException("The run resolves outside the results root.");
        }
        if (!Directory.Exists(resolved))
        {
            throw new ResultNotFoundException($"Result folder '{id}' does not exist.");
        }
        VerifyOpenedChild(resolved, root);
        return resolved;
    }

    public static string PrepareTrash(StudioRootPaths roots)
    {
        var root = CanonicalRoot(roots);
        var trash = Path.Combine(root, TrashName);
        EnsureNoLinks(root, trash);
        if (!Directory.Exists(trash))
        {
            Directory.CreateDirectory(trash);
        }
        if (!Directory.Exists(trash) || ResultFileAccess.IsLink(trash)
            || !ResultFileAccess.IsInside(root, trash))
        {
            throw new UnauthorizedAccessException("The trash directory is not a real child of the results root.");
        }
        VerifyOpenedChild(trash, root, requireChild: false);
        return trash;
    }

    /// <summary>Re-pins an already resolved run just before the single rename boundary.</summary>
    public static void ValidateRunIdentity(string runDirectory, string trash)
    {
        var root = Path.GetDirectoryName(Path.GetFullPath(trash));
        if (string.IsNullOrEmpty(root))
        {
            throw new UnauthorizedAccessException("The trash has no parent root.");
        }
        var relative = Path.GetRelativePath(root, runDirectory);
        if (string.IsNullOrEmpty(relative) || relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || relative.Contains(Path.DirectorySeparatorChar))
        {
            throw new UnauthorizedAccessException("The run is not a direct child of the results root.");
        }
        EnsureNoLinks(root, runDirectory);
        EnsureNoLinks(root, trash);
        if (!ResultFileAccess.IsInside(root, runDirectory) || !Directory.Exists(runDirectory))
        {
            throw new UnauthorizedAccessException("The run is no longer a real child of the results root.");
        }
        VerifyOpenedChild(runDirectory, root);
    }

    /// <summary>Walks each configured component with lstat semantics, including dangling links.</summary>
    public static void EnsureNoLinks(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || Path.IsPathRooted(relative))
        {
            throw new UnauthorizedAccessException("The path is outside its configured root.");
        }
        var current = Path.GetFullPath(root);
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar,
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            var link = new FileInfo(current).LinkTarget ?? new DirectoryInfo(current).LinkTarget;
            if (link != null)
            {
                throw new UnauthorizedAccessException("Symlinks are not permitted in a destructive path.");
            }
        }
    }

    /// <summary>Checks the descriptor that was opened, not just the name it was opened from.</summary>
    private static void VerifyOpenedChild(string directory, string root, bool requireChild = true)
    {
        var child = Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
            .Where(path => !ResultFileAccess.IsLink(path))
            .OrderBy(path => path, StringComparer.Ordinal)
            .FirstOrDefault();
        if (child == null)
        {
            if (requireChild)
            {
                throw new UnauthorizedAccessException("The run has no pinnable source artifact.");
            }
            return;
        }
        using var stream = ResultFileAccess.OpenRead(child, root);
        var real = ResolveOpenedPath(stream.SafeFileHandle.DangerousGetHandle(), child);
        var parent = Path.GetDirectoryName(real);
        if (!string.Equals(parent, Path.GetFullPath(directory), StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("The opened artifact does not belong to this run directory.");
        }
    }

    private static string ResolveOpenedPath(nint handle, string requestedPath)
    {
        if (!OperatingSystem.IsLinux())
        {
            var info = new FileInfo(requestedPath);
            return Path.GetFullPath(info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? requestedPath);
        }
        var buffer = new byte[4096];
        var length = readlink($"/proc/self/fd/{handle.ToInt64()}", buffer, (nuint)buffer.Length);
        if (length <= 0 || length >= buffer.Length)
        {
            throw new IOException("Unable to resolve the opened artifact's real path.");
        }
        return Path.GetFullPath(Encoding.UTF8.GetString(buffer, 0, (int)length));
    }
}
