namespace QuantConnect.WLStyle.Studio.Security;

/// <summary>
/// Resolves a request-supplied relative path beneath one of the configured roots. Absolute paths,
/// parent traversal, dot segments, and symlinks (including dangling links and loops) that escape
/// the root are rejected before the canonical path is returned.
/// </summary>
public sealed class RootedPathResolver
{
    private const int MaxLinkHops = 16;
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
            throw new ArgumentException("A relative child path is required.", nameof(relativePath));
        }

        if (Path.IsPathRooted(relativePath) || relativePath.Contains(':', StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("Absolute paths and drive prefixes are not allowed.");
        }

        var segments = relativePath.Replace('\\', Path.DirectorySeparatorChar)
            .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(segment => segment is ".." or "."))
        {
            throw new UnauthorizedAccessException("Parent or dot segments are not allowed.");
        }

        var canonical = Canonicalize(Path.Combine(new[] { root }.Concat(segments).ToArray()));
        if (!IsInside(root, canonical))
        {
            throw new UnauthorizedAccessException("The resolved path escapes its configured root.");
        }
        return canonical;
    }

    private static bool IsInside(string root, string candidate)
    {
        return candidate != root
            && candidate.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                StringComparison.Ordinal);
    }

    /// <summary>
    /// Inspects link metadata on every path segment without touching Exists, so dangling links
    /// and loops are detected. Each link consumes one bounded hop.
    /// </summary>
    internal static string Canonicalize(string path)
    {
        return Canonicalize(path, 0);
    }

    private static string Canonicalize(string path, int hops)
    {
        var full = Path.GetFullPath(path);
        var rootLength = Path.GetPathRoot(full)?.Length ?? 0;
        var current = rootLength == 0 ? full : full[..rootLength];
        var rest = rootLength == 0 ? full : full[rootLength..];

        foreach (var segment in rest.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(current, segment);
            // LinkTarget is lstat-based: it is populated for dangling links and loops too.
            var linkTarget = new FileInfo(candidate).LinkTarget ?? new DirectoryInfo(candidate).LinkTarget;
            if (linkTarget != null)
            {
                if (hops >= MaxLinkHops)
                {
                    throw new UnauthorizedAccessException("Too many symlink hops while resolving a Studio path.");
                }
                var target = Path.IsPathRooted(linkTarget)
                    ? linkTarget
                    : Path.Combine(Path.GetDirectoryName(candidate)!, linkTarget);
                current = Canonicalize(target, hops + 1);
            }
            else
            {
                current = candidate;
            }
        }
        return Path.GetFullPath(current);
    }
}
