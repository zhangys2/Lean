using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace QuantConnect.WLStyle.Studio.Backtests;

public interface IChildProcess : IAsyncDisposable
{
    Task<int> WaitAsync(CancellationToken cancellationToken);
    Task TeardownAsync(string reason);
    string[] Excerpt();
    int ExitCode { get; }
}

/// <summary>
/// Linux process-group supervisor. The child is started under setsid, so the whole tree shares a
/// process group. Cancel/timeout sends SIGTERM to -pgid, then SIGKILL after a bounded grace period,
/// sweeps /proc for inherited STUDIO_RUN_ID descendants, and drains pipes with a fixed-size buffer
/// and a bounded timeout. No raw output is ever returned to the API.
/// </summary>
public sealed class ChildProcess : IChildProcess
{
    private const int Sigterm = 15;
    private const int Sigkill = 9;
    private const int ChunkBytes = 4096;
    private const int MaxLineBytes = 4096;

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);

    private readonly Process _process;
    private readonly int _pgid;
    private readonly string _runId;
    private readonly int _maxBytes;
    private readonly int _excerptLines;
    private readonly int _graceMs;
    private readonly int _drainMs;
    private readonly ConcurrentQueue<string> _tail = new();
    private Task _stdoutCapture;
    private Task _stderrCapture;
    private int _teardownStarted;

    private ChildProcess(Process process, string runId, int maxBytes, int excerptLines,
        int graceMs, int drainMs, Task stdout, Task stderr)
    {
        _process = process;
        _runId = runId;
        _maxBytes = maxBytes;
        _excerptLines = excerptLines;
        _graceMs = graceMs;
        _drainMs = drainMs;
        // setsid execs the command as this PID in a new session; the observed pgid read right
        // after start can still be the parent's, so the PID itself is authoritative for the group.
        _pgid = process.Id;
        _stdoutCapture = stdout;
        _stderrCapture = stderr;
    }

    public int ExitCode => _process.HasExited ? _process.ExitCode : -1;

    public string[] Excerpt() => _tail.ToArray();

    public static IChildProcess Start(ProcessStartInfo startInfo, string stdoutPath, string stderrPath,
        string runId, BacktestRunOptions options)
    {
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
        // leader, so Process.Id is the group leader and SIGKILL -pgid reaches the whole tree.
        supervised.ArgumentList.Add(startInfo.FileName);
        foreach (var argument in startInfo.ArgumentList)
        {
            supervised.ArgumentList.Add(argument);
        }
        foreach (var pair in startInfo.Environment)
        {
            if (pair.Value != null && !supervised.Environment.ContainsKey(pair.Key))
            {
                supervised.Environment[pair.Key] = pair.Value;
            }
        }
        var process = Process.Start(supervised)
                      ?? throw new InvalidOperationException("Unable to start the supervised child process.");
        var instance = new ChildProcess(process, runId, options.MaxLogBytes, options.MaxExcerptLines,
            options.TeardownMilliseconds, options.DrainMilliseconds,
            Task.CompletedTask, Task.CompletedTask);
        instance._stdoutCapture = instance.DrainAsync(process.StandardOutput, stdoutPath);
        instance._stderrCapture = instance.DrainAsync(process.StandardError, stderrPath);
        return instance;
    }

    public async Task<int> WaitAsync(CancellationToken cancellationToken)
    {
        await _process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        await DrainAsync(cancellationToken).ConfigureAwait(false);
        _process.WaitForExit();
        return ExitCode;
    }

    public async Task TeardownAsync(string reason)
    {
        if (Interlocked.Exchange(ref _teardownStarted, 1) == 1)
        {
            await DrainAsync(CancellationToken.None).ConfigureAwait(false);
            return;
        }
        await Task.Run(() =>
        {
            SignalGroup(Sigterm);
            SweepRunDescendants(Sigterm);
        }).ConfigureAwait(false);
        await Task.Delay(_graceMs).ConfigureAwait(false);
        await Task.Run(() =>
        {
            SignalGroup(Sigkill);
            SweepRunDescendants(Sigkill);
        }).ConfigureAwait(false);
        await DrainAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill();
            }
            // Never block shutdown on a stubborn root; the group has already received SIGKILL.
            _process.WaitForExit(2000);
        }
        catch (InvalidOperationException)
        {
        }
    }

    private async Task DrainAsync(CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(_drainMs);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            await Task.WhenAll(_stdoutCapture, _stderrCapture).WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // A descendant outside the group may hold a pipe; the drain bound wins over EOF.
        }
    }

    private async Task DrainAsync(StreamReader reader, string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
        using (reader)
        using (var file = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read),
                   new UTF8Encoding(false)))
        {
            var buffer = new byte[ChunkBytes];
            var pending = new byte[MaxLineBytes];
            var pendingLength = 0;
            long written = 0;
            int count;
            while ((count = await reader.BaseStream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
            {
                for (var index = 0; index < count; index++)
                {
                    var value = buffer[index];
                    if (value == (byte)'\n')
                    {
                        written = await EmitLine(file, pending, pendingLength, written).ConfigureAwait(false);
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
                written = await EmitLine(file, pending, pendingLength, written).ConfigureAwait(false);
            }
        }
    }

    private async Task<long> EmitLine(StreamWriter file, byte[] pending, int length, long written)
    {
        var text = Encoding.UTF8.GetString(pending, 0, length);
        if (text.Length > 512)
        {
            text = text[..512];
        }
        _tail.Enqueue(text);
        while (_tail.Count > _excerptLines && _tail.TryDequeue(out _))
        {
        }
        var budget = (int)Math.Max(0, _maxBytes - written - 1);
        if (budget == 0)
        {
            return written;
        }
        var usedBytes = 0;
        var kept = 0;
        foreach (var character in text)
        {
            var bytes = Encoding.UTF8.GetByteCount(character.ToString());
            if (usedBytes + bytes > budget)
            {
                break;
            }
            usedBytes += bytes;
            kept++;
        }
        if (kept == 0)
        {
            return written;
        }
        await file.WriteLineAsync(text[..kept]).ConfigureAwait(false);
        return written + usedBytes + 1;
    }

    private void SignalGroup(int signal)
    {
        if (_pgid > 1)
        {
            kill(-_pgid, signal);
        }
    }

    private void SweepRunDescendants(int signal)
    {
        var marker = Encoding.UTF8.GetBytes("STUDIO_RUN_ID=" + _runId);
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            var name = Path.GetFileName(directory);
            if (!int.TryParse(name, out var pid) || pid <= 1 || pid == Environment.ProcessId)
            {
                continue;
            }
            try
            {
                var bytes = File.ReadAllBytes(Path.Combine(directory, "environ"));
                if (!ContainsSequence(bytes, marker))
                {
                    continue;
                }
                kill(pid, signal);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                               or ArgumentException)
            {
                // Process exited or is not readable in this namespace.
            }
        }
    }

    private static bool ContainsSequence(byte[] haystack, byte[] needle)
    {
        if (needle.Length == 0 || haystack.Length < needle.Length)
        {
            return false;
        }
        for (var start = 0; start <= haystack.Length - needle.Length; start++)
        {
            var matches = true;
            for (var index = 0; index < needle.Length; index++)
            {
                if (haystack[start + index] != needle[index])
                {
                    matches = false;
                    break;
                }
            }
            if (matches)
            {
                return true;
            }
        }
        return false;
    }

    private static int ReadProcessGroup(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            var fields = stat[(stat.LastIndexOf(')') + 1)..].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return fields.Length > 2 && int.TryParse(fields[2], out var pgid) ? pgid : pid;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return pid;
        }
    }

    private static string ResolveSetsid()
    {
        var paths = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var directory in paths)
        {
            var candidate = Path.Combine(directory, "setsid");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        throw new InvalidOperationException("setsid is required for supervised process groups.");
    }

    public async ValueTask DisposeAsync()
    {
        await TeardownAsync("dispose").ConfigureAwait(false);
        _process.Dispose();
    }
}
