namespace WLStyle.Studio.Editor;

/// <summary>Prevents an editor build from running beneath ambient MSBuild files.</summary>
internal static class BuildRootGuard
{
    public static string Validate(string path)
    {
        var fullPath = Path.GetFullPath(path);
        EnsureNoLinks(fullPath);

        var current = fullPath;
        while (true)
        {
            if (Directory.Exists(current) &&
                (Directory.EnumerateFileSystemEntries(current, "Directory.Build.*", SearchOption.TopDirectoryOnly).Any() ||
                 Directory.EnumerateFileSystemEntries(current, "Directory.Packages.props", SearchOption.TopDirectoryOnly).Any()))
            {
                throw new EditorValidationException(
                    "Editor compile was refused because an ancestor directory contains MSBuild configuration.");
            }

            var parent = Directory.GetParent(current)?.FullName;
            if (parent is null || string.Equals(parent, current, StringComparison.Ordinal))
            {
                return fullPath;
            }

            current = parent;
        }
    }

    private static void EnsureNoLinks(string path)
    {
        var root = Path.GetPathRoot(path)!;
        var current = root;
        CheckComponent(current);
        foreach (var segment in Path.GetRelativePath(root, path)
                     .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                     .Where(segment => segment.Length > 0))
        {
            current = Path.Combine(current, segment);
            try
            {
                CheckComponent(current);
            }
            catch (FileNotFoundException)
            {
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
        }
    }

    private static void CheckComponent(string path)
    {
        if (new FileInfo(path).LinkTarget is not null || new DirectoryInfo(path).LinkTarget is not null ||
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new EditorPathException("Symlinks and reparse points are not allowed in compile paths.");
        }
    }
}
