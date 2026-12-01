using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace QuantConnect.WLStyle.Studio.History;

/// <summary>An owned Linux file descriptor, closed on dispose.</summary>
internal sealed class Fd : SafeHandleMinusOneIsInvalid
{
    public Fd(int fd) : base(ownsHandle: true) => SetHandle(fd);

    public int Value => (int)handle;

    protected override bool ReleaseHandle() => NativeRunFs.Close((int)handle) == 0;
}

/// <summary>The statx fields destructive custody relies on. Times are seconds plus nanoseconds.</summary>
internal readonly record struct FsStat(
    uint Mode, ulong Inode, uint DevMajor, uint DevMinor, ulong Size, uint Links, uint Uid,
    long MtimeSeconds, uint MtimeNanos, long CtimeSeconds, uint CtimeNanos)
{
    private const uint TypeMask = 0xF000;
    public bool IsDirectory => (Mode & TypeMask) == 0x4000;
    public bool IsRegular => (Mode & TypeMask) == 0x8000;
    public bool IsLink => (Mode & TypeMask) == 0xA000;
    public bool SameObject(FsStat other) =>
        Inode == other.Inode && DevMajor == other.DevMajor && DevMinor == other.DevMinor;
    public bool SameDevice(FsStat other) => DevMajor == other.DevMajor && DevMinor == other.DevMinor;
    /// <summary>Same object and unchanged metadata: ctime cannot be set from user space.</summary>
    public bool SameVersion(FsStat other) => SameObject(other) && Mode == other.Mode && Size == other.Size
        && MtimeSeconds == other.MtimeSeconds && MtimeNanos == other.MtimeNanos
        && CtimeSeconds == other.CtimeSeconds && CtimeNanos == other.CtimeNanos;
}

/// <summary>A native call failed with <see cref="Errno"/>.</summary>
internal sealed class NativeFsException : IOException
{
    public NativeFsException(string operation, int errno)
        : base($"{operation} failed (errno {errno}).") => Errno = errno;

    public int Errno { get; }
}

/// <summary>
/// Directory-handle-relative, no-follow filesystem primitives for the delete path. Everything a
/// destructive step touches is reached from an already opened directory descriptor with
/// O_NOFOLLOW / AT_SYMLINK_NOFOLLOW, so a component swapped for a link is never traversed.
/// Only Linux on x86-64 and arm64 is supported; every other platform fails closed.
/// </summary>
internal static class NativeRunFs
{
    public const int ENOENT = 2;
    public const int EACCES = 13;
    public const int EPERM = 1;
    public const int ESRCH = 3;
    public const int EEXIST = 17;
    public const int EXDEV = 18;
    public const int EBUSY = 16;
    public const int ENOTDIR = 20;
    public const int ELOOP = 40;

    private const int AtFdCwd = -100;
    private const int AtSymlinkNoFollow = 0x100;
    private const int AtEmptyPath = 0x1000;
    private const uint StatxBasicStats = 0x7ff;
    private const uint RenameNoReplaceFlag = 1;
    private const int OReadOnly = 0;
    private const int ONonBlock = 0x800;
    private const int OCloseOnExec = 0x80000;
    /// <summary>Linux <c>O_PATH</c> (same value on x86-64 and aarch64): fstat without read access.</summary>
    private const int OPath = 0x200000;

    private static readonly int ODirectory;
    private static readonly int ONoFollow;

    static NativeRunFs()
    {
        // The two flags that differ between the supported Linux ABIs.
        if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
        {
            ODirectory = 0x4000;
            ONoFollow = 0x8000;
        }
        else
        {
            ODirectory = 0x10000;
            ONoFollow = 0x20000;
        }
    }

    public static bool Supported => OperatingSystem.IsLinux()
        && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;

    [DllImport("libc", EntryPoint = "openat", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int openat(int dirfd, string path, int flags, uint mode);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int close(int fd);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int statx(int dirfd, string path, int flags, uint mask, byte[] buffer);

    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int renameat2(int olddirfd, string oldpath, int newdirfd, string newpath, uint flags);

    [DllImport("libc", EntryPoint = "mkdirat", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int mkdirat(int dirfd, string path, uint mode);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint geteuid();

    [DllImport("libc", EntryPoint = "readlink", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern nint readlink(string path, byte[] buffer, nuint size);

    internal static int Close(int fd) => close(fd);

    public static uint EffectiveUid => geteuid();

    /// <summary>Opens an absolute, already canonical directory (the results root).</summary>
    public static Fd OpenDirectory(string absolutePath) =>
        Open(AtFdCwd, absolutePath, OReadOnly | ODirectory | OCloseOnExec, "open root");

    /// <summary>
    /// Opens an absolute path for fstat (e.g. <c>/proc/&lt;pid&gt;/fd/N</c> or
    /// <c>/proc/&lt;pid&gt;/cwd</c>). Uses <c>O_PATH</c> so an unreadable inode can still be
    /// link-counted. Does not use <see cref="CheckName"/>; callers must pass a trusted path.
    /// </summary>
    public static Fd OpenAbsolute(string absolutePath) =>
        Open(AtFdCwd, absolutePath, OPath | ONonBlock | OCloseOnExec, "open absolute");

    /// <summary>
    /// Link count of the open file behind <paramref name="absolutePath"/> (typically a
    /// <c>/proc/.../fd/N</c> or <c>/proc/.../cwd</c> entry). Null when the path cannot be opened
    /// or statted.
    /// </summary>
    public static uint? TryLinkCount(string absolutePath)
    {
        try
        {
            using var fd = OpenAbsolute(absolutePath);
            return Stat(fd).Links;
        }
        catch (NativeFsException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }
    /// <summary>Opens a direct child directory; a link in its place fails with ELOOP/ENOTDIR.</summary>
    public static Fd OpenDirectoryAt(Fd directory, string name) =>
        Open(directory.Value, CheckName(name), OReadOnly | ODirectory | ONoFollow | OCloseOnExec, "open directory");

    /// <summary>Opens a direct child for reading. O_NONBLOCK keeps a FIFO from blocking the open.</summary>
    public static Fd OpenFileAt(Fd directory, string name) =>
        Open(directory.Value, CheckName(name), OReadOnly | ONoFollow | ONonBlock | OCloseOnExec, "open file");

    public static FsStat StatAt(Fd directory, string name)
    {
        var buffer = new byte[256];
        if (statx(directory.Value, CheckName(name), AtSymlinkNoFollow, StatxBasicStats, buffer) != 0)
        {
            throw new NativeFsException("statx", Marshal.GetLastPInvokeError());
        }
        return Decode(buffer);
    }

    public static FsStat Stat(Fd fd)
    {
        var buffer = new byte[256];
        if (statx(fd.Value, string.Empty, AtEmptyPath | AtSymlinkNoFollow, StatxBasicStats, buffer) != 0)
        {
            throw new NativeFsException("fstat", Marshal.GetLastPInvokeError());
        }
        return Decode(buffer);
    }

    /// <summary>Returns 0 or the errno. Creates nothing when the name already exists.</summary>
    public static int MakeDirectoryAt(Fd directory, string name, uint mode) =>
        mkdirat(directory.Value, CheckName(name), mode) == 0 ? 0 : Marshal.GetLastPInvokeError();

    /// <summary>One renameat2(RENAME_NOREPLACE). Returns 0 or the errno; never copies.</summary>
    public static int RenameNoReplace(Fd fromDirectory, string fromName, Fd toDirectory, string toName) =>
        renameat2(fromDirectory.Value, CheckName(fromName), toDirectory.Value, CheckName(toName), RenameNoReplaceFlag) == 0
            ? 0
            : Marshal.GetLastPInvokeError();

    /// <summary>readlink(2) without following; returns null and the errno on failure.</summary>
    public static string ReadLink(string path, out int errno)
    {
        var buffer = new byte[4096];
        var length = readlink(path, buffer, (nuint)buffer.Length);
        if (length < 0)
        {
            errno = Marshal.GetLastPInvokeError();
            return null;
        }
        if (length >= buffer.Length)
        {
            errno = -1;
            return null;
        }
        errno = 0;
        return System.Text.Encoding.UTF8.GetString(buffer, 0, (int)length);
    }

    /// <summary>
    /// Names inside an opened directory, read through its descriptor (never by pathname), with a
    /// limit checked before each name is kept.
    /// </summary>
    public static List<string> ListNames(Fd directory, int maxEntries, Action onBudgetExceeded)
    {
        var names = new List<string>();
        var options = new EnumerationOptions
        {
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false,
            MatchType = MatchType.Simple
        };
        foreach (var path in Directory.EnumerateFileSystemEntries($"/proc/self/fd/{directory.Value}", "*", options))
        {
            if (names.Count >= maxEntries)
            {
                onBudgetExceeded();
            }
            names.Add(Path.GetFileName(path));
        }
        return names;
    }

    /// <summary>Wraps a descriptor for reading; ownership moves to the returned stream.</summary>
    public static FileStream ReadStream(Fd fd)
    {
        var handle = new SafeFileHandle(fd.DangerousGetHandle(), ownsHandle: true);
        fd.SetHandleAsInvalid();
        return new FileStream(handle, FileAccess.Read, 1);
    }

    private static Fd Open(int dirfd, string path, int flags, string operation)
    {
        var fd = openat(dirfd, path, flags, 0);
        if (fd < 0)
        {
            throw new NativeFsException(operation, Marshal.GetLastPInvokeError());
        }
        return new Fd(fd);
    }

    private static string CheckName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Contains('/') || name.Contains('\0') || name is "." or "..")
        {
            throw new UnauthorizedAccessException("A destructive path component must be a single name.");
        }
        return name;
    }

    private static FsStat Decode(byte[] buffer)
    {
        var span = buffer.AsSpan();
        return new FsStat(
            Mode: BinaryPrimitives.ReadUInt16LittleEndian(span[28..]),
            Inode: BinaryPrimitives.ReadUInt64LittleEndian(span[32..]),
            DevMajor: BinaryPrimitives.ReadUInt32LittleEndian(span[136..]),
            DevMinor: BinaryPrimitives.ReadUInt32LittleEndian(span[140..]),
            Size: BinaryPrimitives.ReadUInt64LittleEndian(span[40..]),
            Links: BinaryPrimitives.ReadUInt32LittleEndian(span[16..]),
            Uid: BinaryPrimitives.ReadUInt32LittleEndian(span[20..]),
            MtimeSeconds: BinaryPrimitives.ReadInt64LittleEndian(span[112..]),
            MtimeNanos: BinaryPrimitives.ReadUInt32LittleEndian(span[120..]),
            CtimeSeconds: BinaryPrimitives.ReadInt64LittleEndian(span[96..]),
            CtimeNanos: BinaryPrimitives.ReadUInt32LittleEndian(span[104..]));
    }
}
