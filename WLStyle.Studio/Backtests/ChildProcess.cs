using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace QuantConnect.WLStyle.Studio.Backtests;

/// <summary>Outcome of the single shared cleanup of a run's process tree.</summary>
public sealed record CleanupResult(bool Reaped, bool Escalated, bool DrainCompleted);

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
}

/// <summary>
/// Linux process-group supervisor. The child is started under setsid (exec in the same PID), so the
/// root PID is the process-group id. Cleanup signals the group and every live process whose
/// environment holds exactly <c>STUDIO_RUN_ID=&lt;run&gt;</c>, waits until <c>kill(-pgid, 0)</c> reports
/// ESRCH and the marker sweep finds nothing, escalates to SIGKILL after the grace period, and gives
/// up only at a hard cap. Pipe readers are byte-bounded and cancelled after a bounded drain. No raw
/// output is ever returned to the API.
/// </summary>
public sealed class ChildProcess : IChildProcess
{
    public const string MarkerVariable = "STUDIO_RUN_ID";

    private const int Sigterm = 15;
    private const int Sigkill = 9;
    private const int Esrch = 3;
    private const int ChunkBytes = 4096;
    private const int MaxLineBytes = 4096;
    private const int PollMilliseconds = 25;

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);

    [DllImport("libc", SetLastError = true)]
    private static extern int pidfd_open(int pid, uint flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int pidfd_send_signal(int pidfd, int signal, IntPtr info, uint flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);

    private static int s_pidfdSupported = 1;

    private readonly Process _process;
    private readonly int _pgid;
    private readonly byte[] _marker;
    private readonly int _maxBytes;
    private readonly int _graceMs;
    private readonly int _drainMs;
    private readonly int _hardCapMs;
    private readonly int _outputEventLines;
    private readonly Action<long, long> _onOutput;
    private readonly CancellationTokenSource _readers = new();
    private readonly object _cleanupLock = new();
    private Task<CleanupResult> _cleanup;
    private Task _stdoutCapture = Task.CompletedTask;
    private Task _stderrCapture = Task.CompletedTask;
    private long _lines;
    private long _bytes;
    private int _disposed;

    private ChildProcess(Process process, string runId, BacktestRunOptions options, Action<long, long> onOutput)
    {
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
        string runId, BacktestRunOptions options, Action<long, long> onOutput = null)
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
        var instance = new ChildProcess(process, runId, options, onOutput);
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
            if (RootExited.IsCompleted && GroupEmpty() && !AnyMarked())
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
            // A holder outside the group and the marker set keeps a pipe open: stop reading anyway.
            _readers.Cancel();
            try
            {
                await captures.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
        return finished;
    }

    private void SignalAll(int signal)
    {
        if (_pgid > 1)
        {
            kill(-_pgid, signal);
        }
        foreach (var target in FindMarked())
        {
            using (target)
            {
                target.Signal(signal);
            }
        }
        try
        {
            if (!_process.HasExited)
            {
                // Before setsid has run, the root is not yet a group leader.
                kill(_pgid, signal);
            }
        }
        catch (InvalidOperationException)
        {
        }
    }

    /// <summary>True when kill(-pgid, 0) reports ESRCH, or only zombies awaiting their adopter remain.</summary>
    private bool GroupEmpty()
    {
        if (_pgid <= 1)
        {
            return true;
        }
        if (kill(-_pgid, 0) != 0 && Marshal.GetLastWin32Error() == Esrch)
        {
            return true;
        }
        foreach (var pid in ProcessIds())
        {
            var stat = ReadStat(pid);
            if (stat.Group == _pgid && stat.State is not ('Z' or 'X' or '\0'))
            {
                return false;
            }
        }
        return true;
    }

    private bool AnyMarked()
    {
        foreach (var pid in ProcessIds())
        {
            if (IsLiveMember(pid))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Live processes whose environment holds exactly this run's marker entry.</summary>
    private List<MarkedProcess> FindMarked()
    {
        var found = new List<MarkedProcess>();
        foreach (var pid in ProcessIds())
        {
            if (!IsLiveMember(pid))
            {
                continue;
            }
            // Take a stable handle, then confirm membership through it: if the PID was reused in
            // between, the handle names a process that is re-checked, never an unchecked stranger.
            var handle = OpenPidfd(pid);
            if (handle >= 0 && !IsLiveMember(pid))
            {
                CloseFd(handle);
                continue;
            }
            found.Add(new MarkedProcess(pid, handle));
        }
        return found;
    }

    private bool IsLiveMember(int pid)
    {
        if (ReadStat(pid).State is 'Z' or 'X' or '\0')
        {
            return false;
        }
        try
        {
            return HasExactEntry(File.ReadAllBytes($"/proc/{pid}/environ"), _marker);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                           or ArgumentException)
        {
            return false;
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

    private static (char State, int Group) ReadStat(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            var fields = stat[(stat.LastIndexOf(')') + 1)..].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var state = fields.Length > 0 && fields[0].Length > 0 ? fields[0][0] : '\0';
            var group = fields.Length > 2 && int.TryParse(fields[2], out var pgid) ? pgid : -1;
            return (state, group);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return ('\0', -1);
        }
    }

    private static int OpenPidfd(int pid)
    {
        if (Volatile.Read(ref s_pidfdSupported) == 0)
        {
            return -1;
        }
        try
        {
            return pidfd_open(pid, 0);
        }
        catch (EntryPointNotFoundException)
        {
            Volatile.Write(ref s_pidfdSupported, 0);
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

    private sealed class MarkedProcess : IDisposable
    {
        private readonly int _pid;
        private int _pidfd;

        public MarkedProcess(int pid, int pidfd)
        {
            _pid = pid;
            _pidfd = pidfd;
        }

        public void Signal(int signal)
        {
            if (_pidfd >= 0)
            {
                pidfd_send_signal(_pidfd, signal, IntPtr.Zero, 0);
            }
            else if (Volatile.Read(ref s_pidfdSupported) == 0)
            {
                kill(_pid, signal);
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
                        written = await EmitLineAsync(file, pending, pendingLength, written).ConfigureAwait(false);
                        pendingLength = 0;
                        continue;
                    }
                    if (pendingLength < pending.Length)
                    {
                        pending[pendingLength++] = value;
                    }
                }
            }
            if (pendingLength > 0)
            {
                await EmitLineAsync(file, pending, pendingLength, written).ConfigureAwait(false);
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

    /// <summary>Writes whole UTF-8 characters only, never more than the per-stream byte budget.</summary>
    private async Task<long> EmitLineAsync(FileStream file, byte[] pending, int length, long written)
    {
        var lines = Interlocked.Increment(ref _lines);
        if (_onOutput != null && _outputEventLines > 0 && lines % _outputEventLines == 0)
        {
            _onOutput(lines, Interlocked.Read(ref _bytes));
        }
        var budget = _maxBytes - written - 1;
        if (budget <= 0)
        {
            return written;
        }
        var encoded = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(pending, 0, length));
        var keep = (int)Math.Min(encoded.Length, budget);
        while (keep > 0 && keep < encoded.Length && (encoded[keep] & 0xC0) == 0x80)
        {
            keep--;
        }
        if (keep == 0)
        {
            return written;
        }
        await file.WriteAsync(encoded.AsMemory(0, keep), _readers.Token).ConfigureAwait(false);
        file.WriteByte((byte)'\n');
        return written + keep + 1;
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
        _readers.Dispose();
        _process.Dispose();
    }
}
