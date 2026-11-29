using System.Runtime.InteropServices;
using System.Text;

namespace QuantConnect.WLStyle.Studio.ResultImport;

/// <summary>
/// Race-resistant file access. A file is opened first; the opened descriptor is then resolved
/// through <c>/proc/self/fd</c> and only accepted when the handle's real target stays inside
/// the configured root. Directory enumeration never follows symlinked entries.
/// </summary>
internal static class ResultFileAccess
{
    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern nint readlink(string path, byte[] buffer, nuint size);

    internal static bool IsLink(string path)
    {
        var info = Directory.Exists(path) ? (FileSystemInfo)new DirectoryInfo(path) : new FileInfo(path);
        return info.LinkTarget != null;
    }

    internal static FileStream OpenRead(string path, string root)
    {
        var stream = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = 4096,
            Options = FileOptions.None
        });
        try
        {
            VerifyOpenedHandle(stream, path, root);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Checks the descriptor that was actually opened, not the requested name. Kept as a seam so
    /// the containment guarantee can be tested independently of the importer's name-based checks.
    /// </summary>
    internal static void VerifyOpenedHandle(FileStream stream, string requestedPath, string root)
    {
        var resolved = ResolveOpenedPath(stream.SafeFileHandle.DangerousGetHandle(), requestedPath);
        if (!IsInside(root, resolved))
        {
            throw new UnauthorizedAccessException("The opened file resolves outside its configured root.");
        }
    }

    private static string ResolveOpenedPath(nint handle, string requestedPath)
    {
        if (!OperatingSystem.IsLinux())
        {
            // No /proc/self/fd on other platforms; resolve the opened name's final link target.
            var info = new FileInfo(requestedPath);
            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            return Path.GetFullPath(target?.FullName ?? requestedPath);
        }

        var buffer = new byte[4096];
        var length = readlink($"/proc/self/fd/{handle.ToInt64()}", buffer, (nuint)buffer.Length);
        if (length <= 0 || length >= buffer.Length)
        {
            throw new IOException("Unable to resolve the real path of an opened result file.");
        }

        return Path.GetFullPath(Encoding.UTF8.GetString(buffer, 0, (int)length));
    }

    internal static bool IsInside(string root, string candidate)
    {
        var canonicalRoot = Path.GetFullPath(root);
        return candidate == canonicalRoot
               || candidate.StartsWith(canonicalRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                   StringComparison.Ordinal);
    }

    internal static IEnumerable<string> EnumerateDirectories(string directory)
    {
        return Directory.EnumerateDirectories(directory)
            .Where(path => !IsLink(path))
            .OrderBy(path => path, StringComparer.Ordinal);
    }

    internal static IEnumerable<string> EnumerateFiles(string directory, string pattern)
    {
        return Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly)
            .Where(path => !IsLink(path))
            .OrderBy(path => path, StringComparer.Ordinal);
    }
}
