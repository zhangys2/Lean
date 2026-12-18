using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace WLStyle.Studio.Editor;

/// <summary>Descriptor-relative operations that do not follow Linux path links.</summary>
internal static class WorkspaceFileSystem
{
    private const int O_RDONLY = 0;
    private const int O_WRONLY = 1;
    private const int EEXIST = 17;
    private const uint S_IRUSR = 0x100;
    private const uint S_IWUSR = 0x80;

    public static void CreateDirectory(string path)
    {
        if (!OperatingSystem.IsLinux())
        {
            Directory.CreateDirectory(path);
            return;
        }

        var flags = WorkspaceLinuxOpenFlags.ForArchitecture(RuntimeInformation.ProcessArchitecture);
        using var directory = OpenDirectory(path, createMissing: true, flags);
    }

    public static FileStream OpenRead(string path)
    {
        if (!OperatingSystem.IsLinux())
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
                FileOptions.SequentialScan);
        }

        var flags = WorkspaceLinuxOpenFlags.ForArchitecture(RuntimeInformation.ProcessArchitecture);
        using var parent = OpenDirectory(Path.GetDirectoryName(path)!, createMissing: false, flags);
        var fd = openat(parent, Path.GetFileName(path), O_RDONLY | flags.NoFollow | flags.CloseOnExec, 0);
        if (fd < 0)
        {
            ThrowPathError(path);
        }

        return new FileStream(new SafeFileHandle((IntPtr)fd, ownsHandle: true), FileAccess.Read, 4096, isAsync: false);
    }

    public static FileStream CreateNewWrite(string path)
    {
        if (!OperatingSystem.IsLinux())
        {
            return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096,
                FileOptions.WriteThrough);
        }

        var flags = WorkspaceLinuxOpenFlags.ForArchitecture(RuntimeInformation.ProcessArchitecture);
        using var parent = OpenDirectory(Path.GetDirectoryName(path)!, createMissing: false, flags);
        var fd = openat(parent, Path.GetFileName(path),
            O_WRONLY | flags.Create | flags.Exclusive | flags.NoFollow | flags.CloseOnExec, S_IRUSR | S_IWUSR);
        if (fd < 0)
        {
            ThrowPathError(path);
        }

        return new FileStream(new SafeFileHandle((IntPtr)fd, ownsHandle: true), FileAccess.Write, 4096, isAsync: false);
    }

    public static void ReplaceFile(string source, string destination)
    {
        if (!OperatingSystem.IsLinux())
        {
            File.Move(source, destination, overwrite: true);
            return;
        }

        var flags = WorkspaceLinuxOpenFlags.ForArchitecture(RuntimeInformation.ProcessArchitecture);
        var sourceDirectory = Path.GetDirectoryName(source)!;
        var destinationDirectory = Path.GetDirectoryName(destination)!;
        if (!string.Equals(Path.GetFullPath(sourceDirectory), Path.GetFullPath(destinationDirectory), StringComparison.Ordinal))
        {
            throw new EditorPathException("Atomic editor saves must stay in one directory.");
        }

        using var parent = OpenDirectory(sourceDirectory, createMissing: false, flags);
        if (renameat(parent, Path.GetFileName(source), parent, Path.GetFileName(destination)) != 0)
        {
            ThrowPathError(destination);
        }
    }

    /// <summary>
    /// Atomic no-replace move, across directories on one filesystem: renameat2 with
    /// RENAME_NOREPLACE on Linux, so an existing target is refused by the kernel instead of a
    /// check-then-write race. The non-Linux fallback is best effort (like the rest of this class).
    /// </summary>
    public static void MoveNoReplace(string source, string destination)
    {
        if (!OperatingSystem.IsLinux())
        {
            File.Move(source, destination, overwrite: false);
            return;
        }

        const uint renameNoReplace = 1;
        var flags = WorkspaceLinuxOpenFlags.ForArchitecture(RuntimeInformation.ProcessArchitecture);
        using var sourceDirectory = OpenDirectory(Path.GetDirectoryName(source)!, createMissing: false, flags);
        using var destinationDirectory = OpenDirectory(Path.GetDirectoryName(destination)!, createMissing: false, flags);
        if (renameat2(sourceDirectory, Path.GetFileName(source),
                destinationDirectory, Path.GetFileName(destination), renameNoReplace) != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == EEXIST)
            {
                throw new EditorConflictException("The target already exists.", string.Empty);
            }
            ThrowPathError(destination, error);
        }
    }

    public static void DeleteFile(string path)
    {
        if (!OperatingSystem.IsLinux())
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
            return;
        }

        var flags = WorkspaceLinuxOpenFlags.ForArchitecture(RuntimeInformation.ProcessArchitecture);
        using var parent = OpenDirectory(Path.GetDirectoryName(path)!, createMissing: false, flags);
        if (unlinkat(parent, Path.GetFileName(path), 0) != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error != 2)
            {
                ThrowPathError(path, error);
            }
        }
    }

    private static SafeFileHandle OpenDirectory(string path, bool createMissing, WorkspaceLinuxOpenFlags.Values flags)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath)!;
        var rootFd = open(root, O_RDONLY | flags.Directory | flags.NoFollow | flags.CloseOnExec, 0);
        if (rootFd < 0)
        {
            ThrowPathError(root);
        }

        SafeFileHandle current = new((IntPtr)rootFd, ownsHandle: true);
        foreach (var segment in Path.GetRelativePath(root, fullPath)
                     .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                     .Where(item => item.Length > 0))
        {
            var nextFd = openat(current, segment, O_RDONLY | flags.Directory | flags.NoFollow | flags.CloseOnExec, 0);
            if (nextFd < 0 && createMissing && Marshal.GetLastPInvokeError() == 2)
            {
                if (mkdirat(current, segment, S_IRUSR | S_IWUSR | 0x40) != 0 && Marshal.GetLastPInvokeError() != EEXIST)
                {
                    current.Dispose();
                    ThrowPathError(Path.Combine(fullPath, segment));
                }

                nextFd = openat(current, segment, O_RDONLY | flags.Directory | flags.NoFollow | flags.CloseOnExec, 0);
            }

            if (nextFd < 0)
            {
                current.Dispose();
                ThrowPathError(Path.Combine(fullPath, segment));
            }

            current.Dispose();
            current = new SafeFileHandle((IntPtr)nextFd, ownsHandle: true);
        }

        return current;
    }

    private static void ThrowPathError(string path, int error = 0)
    {
        error = error == 0 ? Marshal.GetLastPInvokeError() : error;
        if (error is 2 or 20 or 40)
        {
            throw new EditorPathException("Symlinks, reparse points and missing path components are not allowed here.");
        }

        throw new IOException($"Unable to access editor path ({new Win32Exception(error).NativeErrorCode}).");
    }

    [DllImport("libc", SetLastError = true, EntryPoint = "open")]
    private static extern int open(string pathname, int flags, uint mode);

    [DllImport("libc", SetLastError = true, EntryPoint = "openat")]
    private static extern int openat(SafeFileHandle dirfd, string pathname, int flags, uint mode);

    [DllImport("libc", SetLastError = true, EntryPoint = "mkdirat")]
    private static extern int mkdirat(SafeFileHandle dirfd, string pathname, uint mode);

    [DllImport("libc", SetLastError = true, EntryPoint = "renameat")]
    private static extern int renameat(SafeFileHandle olddirfd, string oldpath,
        SafeFileHandle newdirfd, string newpath);

    [DllImport("libc", SetLastError = true, EntryPoint = "renameat2")]
    private static extern int renameat2(SafeFileHandle olddirfd, string oldpath,
        SafeFileHandle newdirfd, string newpath, uint flags);

    [DllImport("libc", SetLastError = true, EntryPoint = "unlinkat")]
    private static extern int unlinkat(SafeFileHandle dirfd, string pathname, int flags);
}
