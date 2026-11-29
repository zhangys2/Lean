namespace QuantConnect.WLStyle.Studio.Security;

/// <summary>
/// Resolves a request-supplied relative path beneath one of the configured roots. Absolute paths,
/// parent traversal, and symlinks that escape the root are rejected before the path is returned.
/// </summary>
public sealed class RootedPathResolver
{
    private readonly Dictionary<string, string> _roots = new(StringComparer.Ordinal);

    public RootedPathResolver(Configuration.StudioRootPaths roots)
    {
        ArgumentNullException.ThrowIfNull(roots);
        _roots[Configuration.StudioRootPaths.NameOfLeanCheckout] = Canonicalize(roots.LeanCheckout);
        _roots[Configuration.StudioRootPaths.NameOfStrategyWorkspace] = Canonicalize(roots.StrategyWorkspace);
        _roots[Configuration.StudioRootPaths.NameOfData] = Canonicalize(roots.Data);
        _roots[Configuration.StudioRootPaths.NameOfResults] = Canonicalize(roots.Results);
    }

    public string Resolve(string rootName, string relativePath)
    {
        if (!_roots.TryGetValue(rootName, out var root))
        {
            throw new ArgumentException($"Unknown Studio root '{rootName}'.", nameof(rootName));
        }

        if (string.IsNullOrWhiteSpace(relativePath) || relativePath.IndexOf('\0') >= 0)
        {
            throw new ArgumentException("A relative path is required.", nameof(relativePath));
        }

        if (Path.IsPathRooted(relativePath) || relativePath.Contains(':', StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("Absolute paths and drive prefixes are not allowed.");
        }

        var segments = relativePath.Replace('\\', Path.DirectorySeparatorChar)
            .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(segment => segment == ".."))
        {
            throw new UnauthorizedAccessException("Parent traversal is not allowed.");
        }

        var combined = Path.GetFullPath(Path.Combine(new[] { root }.Concat(segments).ToArray()));
        var canonical = Canonicalize(combined);
        if (!IsInside(root, canonical))
        {
            throw new UnauthorizedAccessException("The resolved path escapes its configured root.");
        }

        return canonical;
    }

    private static bool IsInside(string root, string candidate)
    {
        return candidate == root
            || candidate.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                StringComparison.Ordinal);
    }

    /// <summary>Follows existing symlinks segment by segment before the containment check.</summary>
    internal static string Canonicalize(string path)
    {
        var full = Path.GetFullPath(path);
        var rootLength = Path.GetPathRoot(full)?.Length ?? 0;
        var current = rootLength == 0 ? full : full[..rootLength];
        var rest = rootLength == 0 ? full : full[rootLength..];

        foreach (var segment in rest.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            FileSystemInfo info = Directory.Exists(current)
                ? new DirectoryInfo(current)
                : File.Exists(current) ? new FileInfo(current) : null;
            if (info != null && info.LinkTarget != null)
            {
                var target = info.ResolveLinkTarget(returnFinalTarget: true);
                if (target != null)
                {
                    current = Path.GetFullPath(target.FullName);
                }
            }
        }

        return Path.GetFullPath(current);
    }
}
