using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace QuantConnect.WLStyle.Studio.Backtests;

/// <summary>Outcome of the single shared cleanup of a run's process tree.</summary>
public sealed record CleanupResult(bool Reaped, bool Escalated, bool DrainCompleted);

/// <summary>
/// The root started but has no stable pidfd. The caller owns teardown: keep admission until the
/// group is verified gone, otherwise persist recovery and quarantine. Never an ordinary launch failure.
/// </summary>
public sealed class RootHandleUnavailableException : Exception
{
    public RootHandleUnavailableException(ChildProcess child)
        : base("No stable process handle for the launched root.")
    {
        Child = child ?? throw new ArgumentNullException(nameof(child));
    }

    public ChildProcess Child { get; }
}

public interface IChildProcess : IAsyncDisposable
{
    /// <summary>Completes with the root's exit code when the root process exits (pipes may still be open).</summary>
    Task<int> RootExited { get; }

    /// <summary>
    /// Returns the one shared cleanup task. The first caller chooses whether the tree is terminated
    /// (cancel/timeout) or given a grace period to exit on its own (natural root exit). The task
    /// completes only after the process group is empty and no process carries the run marker, or at
    /// the hard cap, which reports <see cref="CleanupResult.Reaped"/> = false.
    /// </summary>
    Task<CleanupResult> CleanupAsync(bool terminate);

    int ExitCode { get; }

    int ProcessGroup { get; }
}

/// <summary>What one /proc or signal observation established about a process.</summary>
public enum ProbeResult { Gone, Member, NotMember, Unreadable, Unknown }

/// <summary>
/// Linux process-group supervisor. The child is started under setsid (exec in the same PID), so the
/// root PID is the process-group id. Cleanup signals the group via <c>kill(-pgid, …)</c> and every
/// live process whose environment holds exactly <c>STUDIO_RUN_ID=&lt;run&gt;</c> via pidfd only
/// (never a bare numeric PID for members). The tree counts as gone only when
/// <c>kill(-pgid, 0)</c> fails with ESRCH (zombies still count) and the marker sweep finds no live,
/// unknown or unsignalable member. A member without a stable handle keeps cleanup open until the
/// hard cap. Pipe readers are byte-bounded and abandoned after a bounded drain. No raw output is
/// ever returned to the API.
/// </summary>
public sealed class ChildProcess : IChildProcess
{
    public const string MarkerVariable = "STUDIO_RUN_ID";

    private const int Sigterm = 15;
    private const int Sigkill = 9;
    private const int Esrch = 3;
    private const int ChunkBytes = 4096;
    private const int MaxLineBytes = 4096;
    // Appended immediately before the newline of a record clipped by the per-line bound. 0xFF is
    // never written from source text (UTF-8 decode normalizes invalid bytes to U+FFFD), so the
    // reader can tell a complete newline-terminated record from a capture-synthesized one.
    private const byte IncompleteRecord = 0xFF;
    private const int PollMilliseconds = 25;

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);

    [DllImport("libc", SetLastError = true)]
    private static extern int pidfd_open(int pid, uint flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int pidfd_send_signal(int pidfd, int signal, IntPtr info, uint flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);


    private readonly Process _process;
    private readonly int _pgid;
    private readonly byte[] _marker;
    private readonly int _maxBytes;
    private readonly int _graceMs;
    private readonly int _drainMs;
    private readonly int _hardCapMs;
    private readonly int _outputEventLines;
    private readonly Action<long, long> _onOutput;
    private readonly Func<string, bool> _fault;
    private int _rootPidfd = -1;
    private bool _groupGone;
    private readonly CancellationTokenSource _readers = new();
    private readonly object _cleanupLock = new();
    private Task<CleanupResult> _cleanup;
    private Task _stdoutCapture = Task.CompletedTask;
    private Task _stderrCapture = Task.CompletedTask;
    private long _lines;
    private long _bytes;
    private int _disposed;

    private ChildProcess(Process process, string runId, BacktestRunOptions options, Action<long, long> onOutput,
        Func<string, bool> fault)
    {
        _fault = fault;
        _process = process;
        // setsid execs the command as this PID in a new session, so the PID is the group id.
        _pgid = process.Id;
        _marker = Encoding.UTF8.GetBytes(MarkerVariable + "=" + runId);
        _maxBytes = options.MaxLogBytes;
        _graceMs = options.TeardownMilliseconds;
        _drainMs = options.DrainMilliseconds;
        _hardCapMs = Math.Max(options.ReapHardCapMilliseconds, options.TeardownMilliseconds + 500);
        _outputEventLines = options.OutputEventLines;
        _onOutput = onOutput;
        RootExited = WaitRootAsync();
    }

    public Task<int> RootExited { get; }

    public int ProcessGroup => _pgid;

    public int ExitCode
    {
        get
        {
            try
            {
                return _process.HasExited ? _process.ExitCode : -1;
            }
            catch (InvalidOperationException)
            {
                return -1;
            }
        }
    }

    /// <summary>
    /// Starts <paramref name="startInfo"/> under setsid. The constructed environment is copied
    /// verbatim, so run-local values (TMPDIR, the run marker) always win over anything inherited.
    /// </summary>
    public static ChildProcess Start(ProcessStartInfo startInfo, string stdoutPath, string stderrPath,
        string runId, BacktestRunOptions options, Action<long, long> onOutput = null, Func<string, bool> fault = null)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        if (!startInfo.Environment.TryGetValue(MarkerVariable, out var marker)
            || !string.Equals(marker, runId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The child environment must carry this run's marker.");
        }
        var supervised = new ProcessStartInfo
        {
            FileName = ResolveSetsid(),
            WorkingDirectory = startInfo.WorkingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        // No --wait: setsid execs the command in this same PID when it is not already a group
        // leader, so Process.Id is the group leader and kill(-pgid) reaches the whole group.
        supervised.ArgumentList.Add(startInfo.FileName);
        foreach (var argument in startInfo.ArgumentList)
        {
            supervised.ArgumentList.Add(argument);
        }
        supervised.Environment.Clear();
        foreach (var pair in startInfo.Environment)
        {
            if (pair.Value != null)
            {
                supervised.Environment[pair.Key] = pair.Value;
            }
        }
        var process = Process.Start(supervised)
                      ?? throw new InvalidOperationException("Unable to start the supervised child process.");
        var instance = new ChildProcess(process, runId, options, onOutput, fault);
        // The root is our unreaped child, so its PID cannot be reused yet: take a stable handle now.
        // The fault callback may block (tests wait for a forked descendant) before forcing failure.
        instance._rootPidfd = fault?.Invoke("root-pidfd") == true ? -1 : OpenPidfd(process.Id);
        if (instance._rootPidfd < 0)
        {
            // Owned teardown: do not Kill-and-forget. The coordinator reaps the group (or quarantines).
            // Without a stable identity the root is never signalled by bare numeric PID later.
            throw new RootHandleUnavailableException(instance);
        }
        instance._stdoutCapture = instance.CaptureAsync(process.StandardOutput.BaseStream, stdoutPath);
        instance._stderrCapture = instance.CaptureAsync(process.StandardError.BaseStream, stderrPath);
        return instance;
    }

    public Task<CleanupResult> CleanupAsync(bool terminate)
    {
        lock (_cleanupLock)
        {
            return _cleanup ??= Task.Run(() => RunCleanupAsync(terminate));
        }
    }

    private async Task<int> WaitRootAsync()
    {
        try
        {
            await _process.WaitForExitAsync().ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
        }
        return ExitCode;
    }

    private async Task<CleanupResult> RunCleanupAsync(bool terminate)
    {
        var clock = Stopwatch.StartNew();
        if (terminate)
        {
            SignalAll(Sigterm);
        }
        var gone = await WaitUntilGoneAsync(clock, _graceMs).ConfigureAwait(false);
        var escalated = false;
        while (!gone && clock.ElapsedMilliseconds < _hardCapMs)
        {
            escalated = true;
            // Repeat every round: a member may have forked since the previous sweep.
            SignalAll(Sigkill);
            gone = await WaitUntilGoneAsync(clock,
                (int)Math.Min(_hardCapMs, clock.ElapsedMilliseconds + 250)).ConfigureAwait(false);
        }
        var drained = await DrainAsync().ConfigureAwait(false);
        return new CleanupResult(gone, escalated, drained);
    }

    private async Task<bool> WaitUntilGoneAsync(Stopwatch clock, long untilMs)
    {
        while (true)
        {
            if (_fault?.Invoke("not-gone") != true && RootExited.IsCompleted && GroupEmpty() && !AnyMarked())
            {
                return true;
            }
            if (clock.ElapsedMilliseconds >= untilMs)
            {
                return false;
            }
            await Task.Delay(PollMilliseconds).ConfigureAwait(false);
        }
    }

    private async Task<bool> DrainAsync()
    {
        var captures = Task.WhenAll(_stdoutCapture, _stderrCapture);
        var finished = await Task.WhenAny(captures, Task.Delay(_drainMs)).ConfigureAwait(false) == captures;
        if (!finished)
        {
            // A holder outside the group and the marker set keeps a pipe open: stop reading anyway,
            // and do not wait unboundedly for a reader stuck in its own callback.
            _readers.Cancel();
            await Task.WhenAny(captures, Task.Delay(_drainMs)).ConfigureAwait(false);
        }
        return finished;
    }

    private void SignalAll(int signal)
    {
        if (_pgid > 1 && !_groupGone)
        {
            // The PGID cannot be reused while the group still has a member; once ESRCH has been
            // seen the group is latched gone and never signalled again.
            if (kill(-_pgid, signal) != 0 && Marshal.GetLastWin32Error() == Esrch)
            {
                _groupGone = true;
            }
        }
        foreach (var target in FindMarked())
        {
            using (target)
            {
                target.Signal(signal);
            }
        }
        if (_rootPidfd >= 0 && !RootExited.IsCompleted)
        {
            pidfd_send_signal(_rootPidfd, signal, IntPtr.Zero, 0);
        }
    }

    /// <summary>Literal rule: the group is empty only when kill(-pgid, 0) fails with ESRCH.</summary>
    private bool GroupEmpty()
    {
        if (_groupGone || _pgid <= 1)
        {
            return true;
        }
        if (kill(-_pgid, 0) != 0 && Marshal.GetLastWin32Error() == Esrch)
        {
            _groupGone = true;
            return true;
        }
        return false;
    }

    /// <summary>True while any process is a live member, or cannot be classified.</summary>
    private bool AnyMarked()
    {
        foreach (var pid in ProcessIds())
        {
            if (Probe(pid) is ProbeResult.Member or ProbeResult.Unknown)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Live members. One without a stable handle is returned unsignalable, never by number.</summary>
    private List<MarkedProcess> FindMarked()
    {
        var found = new List<MarkedProcess>();
        foreach (var pid in ProcessIds())
        {
            if (Probe(pid) != ProbeResult.Member)
            {
                continue;
            }
            // Take a stable handle, then confirm membership through it: if the PID was reused in
            // between, the handle names a process that is re-checked, never an unchecked stranger.
            var handle = _fault?.Invoke("pidfd-open") == true ? -1 : OpenPidfd(pid);
            if (handle >= 0 && Probe(pid) != ProbeResult.Member)
            {
                CloseFd(handle);
                continue;
            }
            found.Add(new MarkedProcess(handle));
        }
        return found;
    }

    /// <summary>
    /// Gone: no such process or a zombie (cannot be signalled; the group check covers in-group
    /// zombies). Unreadable: another user's process, which we could not signal anyway. Unknown:
    /// any other failure, which keeps cleanup open (fail closed).
    /// </summary>
    internal ProbeResult Probe(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            var fields = stat[(stat.LastIndexOf(')') + 1)..].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 0 || fields[0] is "Z" or "X" or "x")
            {
                return ProbeResult.Gone;
            }
            return HasExactEntry(File.ReadAllBytes($"/proc/{pid}/environ"), _marker)
                ? ProbeResult.Member
                : ProbeResult.NotMember;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return ProbeResult.Gone;
        }
        catch (UnauthorizedAccessException)
        {
            return ProbeResult.Unreadable;
        }
        catch (IOException exception) when (exception.HResult == 3 /* ESRCH */)
        {
            return ProbeResult.Gone;
        }
        catch (Exception)
        {
            return ProbeResult.Unknown;
        }
    }

    private static IEnumerable<int> ProcessIds()
    {
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (int.TryParse(Path.GetFileName(directory), out var pid) && pid > 1 && pid != Environment.ProcessId)
            {
                yield return pid;
            }
        }
    }

    /// <summary>True when a live process (not a zombie) carries exactly this marker entry.</summary>
    public static bool AnyLiveMember(string markerEntry)
    {
        var marker = Encoding.UTF8.GetBytes(markerEntry);
        foreach (var pid in ProcessIds())
        {
            try
            {
                var stat = File.ReadAllText($"/proc/{pid}/stat");
                var state = stat[(stat.LastIndexOf(')') + 1)..].TrimStart();
                if (state.Length == 0 || state[0] is 'Z' or 'X')
                {
                    continue;
                }
                if (HasExactEntry(File.ReadAllBytes($"/proc/{pid}/environ"), marker))
                {
                    return true;
                }
            }
            catch (Exception)
            {
            }
        }
        return false;
    }

    /// <summary>
    /// Literal ESRCH rule for a stored process group: true until <c>kill(-pgid, 0)</c> returns ESRCH
    /// (a zombie-only group still counts as present).
    /// </summary>
    public static bool GroupExists(int pgid)
    {
        if (pgid <= 1)
        {
            return false;
        }
        return kill(-pgid, 0) == 0 || Marshal.GetLastWin32Error() != Esrch;
    }

    /// <summary>Exact match of one NUL-separated environment entry; substrings never match.</summary>
    internal static bool HasExactEntry(byte[] environment, byte[] entry)
    {
        var start = 0;
        for (var index = 0; index <= environment.Length; index++)
        {
            if (index < environment.Length && environment[index] != 0)
            {
                continue;
            }
            if (index - start == entry.Length && environment.AsSpan(start, entry.Length).SequenceEqual(entry))
            {
                return true;
            }
            start = index + 1;
        }
        return false;
    }

    private static int OpenPidfd(int pid)
    {
        try
        {
            return pidfd_open(pid, 0);
        }
        catch (EntryPointNotFoundException)
        {
            return -1;
        }
    }

    private static void CloseFd(int fd)
    {
        if (fd >= 0)
        {
            close(fd);
        }
    }

    /// <summary>A member to signal through its pidfd. Without one it is deliberately never signalled.</summary>
    private sealed class MarkedProcess : IDisposable
    {
        private int _pidfd;

        public MarkedProcess(int pidfd) => _pidfd = pidfd;

        public void Signal(int signal)
        {
            if (_pidfd >= 0)
            {
                // ESRCH means it is already gone; any other error leaves it a live member, which
                // keeps cleanup open until it exits or the hard cap is reached.
                pidfd_send_signal(_pidfd, signal, IntPtr.Zero, 0);
            }
        }

        public void Dispose()
        {
            CloseFd(_pidfd);
            _pidfd = -1;
        }
    }

    private async Task CaptureAsync(Stream stream, string path)
    {
        try
        {
            await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            var buffer = new byte[ChunkBytes];
            var pending = new byte[MaxLineBytes];
            var pendingLength = 0;
            var clipped = false;
            long written = 0;
            int count;
            while ((count = await stream.ReadAsync(buffer, _readers.Token).ConfigureAwait(false)) > 0)
            {
                Interlocked.Add(ref _bytes, count);
                for (var index = 0; index < count; index++)
                {
                    var value = buffer[index];
                    if (value == (byte)'\n')
                    {
                        written = await EmitLineAsync(file, pending, pendingLength, written, !clipped)
                            .ConfigureAwait(false);
                        pendingLength = 0;
                        clipped = false;
                        continue;
                    }
                    if (pendingLength < pending.Length)
                    {
                        pending[pendingLength++] = value;
                    }
                    else
                    {
                        clipped = true;
                    }
                }
            }
            if (pendingLength > 0)
            {
                await EmitLineAsync(file, pending, pendingLength, written, !clipped).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Drain deadline reached: the reader is abandoned deliberately.
        }
        catch (IOException)
        {
        }
        finally
        {
            stream.Dispose();
        }
    }

    /// <summary>
    /// Writes whole UTF-8 characters only, never more than the per-stream byte budget. A complete
    /// record ends with its source newline; a record clipped by the per-line bound or by the byte
    /// budget carries <see cref="IncompleteRecord"/> before the newline. Once the budget clips a
    /// record, nothing more is written for this capture, so a later record can never be joined
    /// onto the fragment and the exact cap is still reached when the prefix has room.
    /// </summary>
    private async Task<long> EmitLineAsync(FileStream file, byte[] pending, int length, long written, bool complete)
    {
        var lines = Interlocked.Increment(ref _lines);
        if (_onOutput != null && _outputEventLines > 0 && lines % _outputEventLines == 0)
        {
            _onOutput(lines, Interlocked.Read(ref _bytes));
        }
        var encoded = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(pending, 0, length));
        var remaining = _maxBytes - written;
        var terminator = complete ? 1 : 2;
        if (encoded.Length <= remaining - terminator)
        {
            if (encoded.Length > 0)
            {
                await file.WriteAsync(encoded.AsMemory(), _readers.Token).ConfigureAwait(false);
            }
            if (!complete)
            {
                file.WriteByte(IncompleteRecord);
            }
            file.WriteByte((byte)'\n');
            return written + encoded.Length + terminator;
        }
        if (remaining <= 2)
        {
            return _maxBytes;
        }
        // Budget-clipped record: keep room for the incomplete marker and newline, then stop.
        var keep = (int)Math.Min(encoded.Length, remaining - 2);
        while (keep > 0 && keep < encoded.Length && (encoded[keep] & 0xC0) == 0x80)
        {
            keep--;
        }
        if (keep > 0)
        {
            await file.WriteAsync(encoded.AsMemory(0, keep), _readers.Token).ConfigureAwait(false);
        }
        file.WriteByte(IncompleteRecord);
        file.WriteByte((byte)'\n');
        return _maxBytes;
    }

    private static string ResolveSetsid()
    {
        foreach (var candidate in new[] { "/usr/bin/setsid", "/bin/setsid" })
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        throw new InvalidOperationException("setsid is required for supervised process groups.");
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }
        await CleanupAsync(terminate: true).ConfigureAwait(false);
        CloseFd(_rootPidfd);
        _rootPidfd = -1;
        _readers.Dispose();
        _process.Dispose();
    }
}
