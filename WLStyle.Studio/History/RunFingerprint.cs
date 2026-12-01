using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace QuantConnect.WLStyle.Studio.History;

/// <summary>A delete step refused for a stated reason; mapped 1:1 to an HTTP status and code.</summary>
public sealed class DeleteRefusedException : InvalidOperationException
{
    public DeleteRefusedException(int status, string code, string reason) : base(reason)
    {
        Status = status;
        Code = code;
        Reason = reason;
    }

    public int Status { get; }
    public string Code { get; }
    public string Reason { get; }

    public static DeleteRefusedException NotARun(string reason) => new(404, "not-a-run", reason);
    public static DeleteRefusedException Active(string reason) => new(409, "run-active", reason);
    public static DeleteRefusedException ActiveUnknown(string reason) => new(409, "run-active-unknown", reason);
    public static DeleteRefusedException Changed(string reason) => new(409, "run-changed", reason);
    public static DeleteRefusedException TrashUnavailable(string reason) => new(409, "trash-unavailable", reason);
    public static DeleteRefusedException TooLarge(string reason) => new(413, "run-too-large", reason);
}

/// <summary>What a confirmation is bound to: the pinned run directory and its whole inventory.</summary>
internal sealed record RunSnapshot(string Fingerprint, FsStat Run, int Entries, long BytesHashed);

/// <summary>
/// Identity of a whole run, captured through directory handles without following links. Each
/// record is length-framed: relative name, type, device, inode, mode, size, link count, mtime and
/// ctime for every directory and file (the run directory itself included), plus the SHA-256 of
/// every regular file. Entry count, depth and hashed bytes are budgeted before the work is done;
/// symlinks and special files refuse the run, and so does a subtree on another filesystem.
/// </summary>
internal static class RunFingerprint
{
    internal const int MaxEntries = 4096;
    internal const int MaxDepth = 16;
    internal const int MaxNameBytes = 1024;

    /// <summary>Budget seam: total bytes hashed per capture (default 256 MiB).</summary>
    internal static long MaxHashBytes { get; set; } = 256L * 1024 * 1024;

    private static int _inventoryReads;

    /// <summary>Test seam: inventory entries inspected so far, so a refused request can prove it read none.</summary>
    internal static int InventoryReads
    {
        get => Volatile.Read(ref _inventoryReads);
        set => Volatile.Write(ref _inventoryReads, value);
    }

    /// <param name="rootRecord">
    /// Optional metadata used only for the <c>.</c> directory frame. After <c>renameat2</c> the
    /// run directory's ctime changes; pass the confirmed <see cref="FsStat"/> so a post-move
    /// capture hashes the live <c>named</c> record with only ctime copied from the confirmation.
    /// </param>
    public static RunSnapshot Capture(Fd root, string id, FsStat? rootRecord = null)
    {
        FsStat named;
        try
        {
            named = NativeRunFs.StatAt(root, id);
        }
        catch (NativeFsException exception) when (exception.Errno == NativeRunFs.ENOENT)
        {
            throw DeleteRefusedException.Changed("the run folder is no longer present");
        }
        if (!named.IsDirectory)
        {
            throw new UnauthorizedAccessException("The run is not a real directory.");
        }
        if (rootRecord is { } expectedRoot && !named.SameObject(expectedRoot))
        {
            throw DeleteRefusedException.Changed("the run folder was replaced during inspection");
        }
        using var run = OpenDirectory(root, id, named);
        var state = new CaptureState(named);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Frame(hash, "studio-run-fingerprint/v2");
        // Post-move: keep live mode/mtime/nlink/size; only ctime is pinned (renameat2 updates it).
        var rootFrame = rootRecord is { } confirmed
            ? named with { CtimeSeconds = confirmed.CtimeSeconds, CtimeNanos = confirmed.CtimeNanos }
            : named;
        Record(hash, ".", "dir", rootFrame, null);
        Walk(run, string.Empty, 0, state, hash);
        return new RunSnapshot(Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(),
            named, state.Entries, state.Bytes);
    }

    private sealed class CaptureState
    {
        public CaptureState(FsStat run) => Run = run;
        public FsStat Run { get; }
        public int Entries;
        public long Bytes;
    }

    private static void Walk(Fd directory, string relative, int depth, CaptureState state, IncrementalHash hash)
    {
        if (depth > MaxDepth)
        {
            throw DeleteRefusedException.TooLarge("the run is nested deeper than the delete budget");
        }
        var names = NativeRunFs.ListNames(directory, MaxEntries - state.Entries,
            () => throw DeleteRefusedException.TooLarge("the run has more entries than the delete budget"));
        names.Sort(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (++state.Entries > MaxEntries)
            {
                throw DeleteRefusedException.TooLarge("the run has more entries than the delete budget");
            }
            Interlocked.Increment(ref _inventoryReads);
            var path = relative.Length == 0 ? name : relative + "/" + name;
            if (Encoding.UTF8.GetByteCount(path) > MaxNameBytes)
            {
                throw DeleteRefusedException.TooLarge("a run entry name exceeds the delete budget");
            }
            FsStat entry;
            try
            {
                entry = NativeRunFs.StatAt(directory, name);
            }
            catch (NativeFsException exception) when (exception.Errno == NativeRunFs.ENOENT)
            {
                throw DeleteRefusedException.Changed("a run entry disappeared during inspection");
            }
            if (entry.IsLink)
            {
                throw new UnauthorizedAccessException("A symlink in a run invalidates its identity.");
            }
            if (!entry.SameDevice(state.Run))
            {
                throw DeleteRefusedException.TrashUnavailable("the run spans more than one filesystem");
            }
            if (entry.IsDirectory)
            {
                Record(hash, path, "dir", entry, null);
                using var child = OpenDirectory(directory, name, entry);
                Walk(child, path, depth + 1, state, hash);
            }
            else if (entry.IsRegular)
            {
                if (entry.Links > 1)
                {
                    throw new UnauthorizedAccessException(
                        "A hard-linked file in a run is not deletable through Studio.");
                }
                if ((long)entry.Size > MaxHashBytes - state.Bytes)
                {
                    throw DeleteRefusedException.TooLarge("the run's files exceed the delete hashing budget");
                }
                Record(hash, path, "file", entry, HashFile(directory, name, entry, state));
            }
            else
            {
                throw new UnauthorizedAccessException("A special file in a run is not deletable through Studio.");
            }
        }
    }

    private static Fd OpenDirectory(Fd parent, string name, FsStat expected)
    {
        Fd fd;
        try
        {
            fd = NativeRunFs.OpenDirectoryAt(parent, name);
        }
        catch (NativeFsException exception) when (exception.Errno is NativeRunFs.ELOOP or NativeRunFs.ENOTDIR)
        {
            throw new UnauthorizedAccessException("A run directory was replaced by a link.");
        }
        catch (NativeFsException exception) when (exception.Errno == NativeRunFs.ENOENT)
        {
            throw DeleteRefusedException.Changed("a run directory disappeared during inspection");
        }
        if (!NativeRunFs.Stat(fd).SameObject(expected))
        {
            fd.Dispose();
            throw DeleteRefusedException.Changed("a run directory changed during inspection");
        }
        return fd;
    }

    private static string HashFile(Fd directory, string name, FsStat expected, CaptureState state)
    {
        Fd fd;
        try
        {
            fd = NativeRunFs.OpenFileAt(directory, name);
        }
        catch (NativeFsException exception) when (exception.Errno is NativeRunFs.ELOOP)
        {
            throw new UnauthorizedAccessException("A run file was replaced by a link.");
        }
        catch (NativeFsException exception) when (exception.Errno == NativeRunFs.ENOENT)
        {
            throw DeleteRefusedException.Changed("a run file disappeared during inspection");
        }
        var opened = NativeRunFs.Stat(fd);
        if (!opened.IsRegular || !opened.SameObject(expected))
        {
            fd.Dispose();
            throw DeleteRefusedException.Changed("a run file changed during inspection");
        }
        using var stream = NativeRunFs.ReadStream(fd);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        var remaining = (long)expected.Size;
        while (remaining > 0)
        {
            var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read == 0)
            {
                throw DeleteRefusedException.Changed("a run file shrank during inspection");
            }
            hash.AppendData(buffer, 0, read);
            remaining -= read;
        }
        if (stream.Read(buffer, 0, 1) != 0)
        {
            throw DeleteRefusedException.Changed("a run file grew during inspection");
        }
        state.Bytes += (long)expected.Size;
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static void Record(IncrementalHash hash, string path, string type, FsStat stat, string content)
    {
        Frame(hash, "entry");
        Frame(hash, path);
        Frame(hash, type);
        Frame(hash, string.Join(':',
            stat.DevMajor.ToString(CultureInfo.InvariantCulture), stat.DevMinor.ToString(CultureInfo.InvariantCulture),
            stat.Inode.ToString(CultureInfo.InvariantCulture), stat.Mode.ToString(CultureInfo.InvariantCulture),
            stat.Size.ToString(CultureInfo.InvariantCulture), stat.Links.ToString(CultureInfo.InvariantCulture),
            stat.MtimeSeconds.ToString(CultureInfo.InvariantCulture), stat.MtimeNanos.ToString(CultureInfo.InvariantCulture),
            stat.CtimeSeconds.ToString(CultureInfo.InvariantCulture), stat.CtimeNanos.ToString(CultureInfo.InvariantCulture)));
        Frame(hash, content ?? "-");
    }

    /// <summary>Length-prefixed, so no name can be confused with a field boundary.</summary>
    private static void Frame(IncrementalHash hash, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
        hash.AppendData(length);
        hash.AppendData(bytes);
    }
}
