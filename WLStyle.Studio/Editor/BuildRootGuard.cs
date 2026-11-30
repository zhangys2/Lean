namespace WLStyle.Studio.Editor;

/// <summary>Prevents an editor build from running beneath ambient MSBuild files.</summary>
internal static class BuildRootGuard
{
    public static string Validate(string path)
    {
        var fullPath = Path.GetFullPath(path);
        try
        {
            EnsureNoLinks(fullPath);
            if (!DirectoryExists(fullPath))
            {
                return fullPath;
            }

            var configuration = Directory.EnumerateFileSystemEntries(
                    fullPath, "Directory.Build.*", SearchOption.TopDirectoryOnly)
                .Concat(Directory.EnumerateFileSystemEntries(
                    fullPath, "Directory.Packages.props", SearchOption.TopDirectoryOnly))
                .FirstOrDefault();
            if (configuration is not null)
            {
                throw new EditorValidationException(
                    $"Editor compile was refused because the build root contains MSBuild configuration at '{configuration}'.");
            }

            return fullPath;
        }
        catch (EditorValidationException)
        {
            throw;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            throw new EditorValidationException(
                $"Unable to inspect editor build root '{fullPath}': {ex.Message}");
        }
    }

    private static bool DirectoryExists(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.Directory) == 0)
            {
                throw new EditorValidationException($"Editor build root '{path}' is not a directory.");
            }
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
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
