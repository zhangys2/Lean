using QuantConnect.WLStyle.Studio.Api;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.ResultImport;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.History;

/// <summary>
/// Deletes one run folder beneath the canonical results root. Every path is resolved by A1's
/// RootedPathResolver, and every entry is inspected without following links. A symlink anywhere
/// in the tree refuses the whole operation; no target outside the root can be reached.
/// </summary>
public sealed class RunFolderDeleter
{
    private readonly RootedPathResolver _resolver;
    private readonly StudioRootPaths _roots;
    private readonly string _canonicalRoot;

    public RunFolderDeleter(RootedPathResolver resolver, StudioRootPaths roots)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _roots = roots ?? throw new ArgumentNullException(nameof(roots));
        _canonicalRoot = RootedPathResolver.Canonicalize(roots.Results);
    }

    public string ResolveRun(string id, out string configured)
    {
        if (!ResultsEndpoints.IsSafeId(id))
        {
            throw new UnauthorizedAccessException("A run id must be a single result folder name.");
        }
        configured = Path.Combine(_roots.Results, id);
        if (ResultFileAccess.IsLink(configured))
        {
            throw new UnauthorizedAccessException("A symlinked run folder cannot be deleted.");
        }
        var resolved = _resolver.Resolve(StudioRootPaths.NameOfResults, id);
        if (ResultFileAccess.IsLink(resolved)
            || !ResultFileAccess.IsInside(_canonicalRoot, resolved))
        {
            throw new UnauthorizedAccessException("The run folder is not a directory inside the results root.");
        }
        if (!Directory.Exists(resolved))
        {
            throw new ResultNotFoundException($"Result folder '{id}' does not exist.");
        }
        return resolved;
    }

    public void EnsureNoLinks(string runDirectory)
    {
        Walk(runDirectory, new List<string>(), new List<string>());
    }

    public void Delete(string runDirectory)
    {
        var files = new List<string>();
        var directories = new List<string>();
        Walk(runDirectory, files, directories);

        foreach (var file in files)
        {
            File.Delete(file);
        }
        // Children were added before their parents, so reverse order removes deepest first.
        for (var index = directories.Count - 1; index >= 0; index--)
        {
            Directory.Delete(directories[index], recursive: false);
        }
    }

    private static void Walk(string directory, List<string> files, List<string> directories)
    {
        if (ResultFileAccess.IsLink(directory))
        {
            throw new UnauthorizedAccessException("Symlinks are never followed during deletion.");
        }
        directories.Add(directory);
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory)
                     .OrderBy(path => path, StringComparer.Ordinal))
        {
            if (ResultFileAccess.IsLink(entry))
            {
                throw new UnauthorizedAccessException("Symlinks are never followed during deletion.");
            }
            if (Directory.Exists(entry))
            {
                Walk(entry, files, directories);
            }
            else
            {
                files.Add(entry);
            }
        }
    }
}
