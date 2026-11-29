using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace QuantConnect.WLStyle.Studio.Backtests;

/// <summary>
/// A launched child with bounded capture. stdout/stderr are drained continuously so the child
/// cannot block on a full pipe; only the first <see cref="_maxBytes"/> bytes reach disk and only
/// the last <see cref="_excerptLines"/> lines are exposed to SSE/the manifest.
/// </summary>
public sealed class ChildProcess : IDisposable
{
    private readonly Process _process;
    private readonly int _maxBytes;
    private readonly int _excerptLines;
    private readonly ConcurrentQueue<string> _tail = new();
    private Task _stdoutCapture = Task.CompletedTask;
    private Task _stderrCapture = Task.CompletedTask;

    private ChildProcess(Process process, int maxBytes, int excerptLines)
    {
        _process = process;
        _maxBytes = maxBytes;
        _excerptLines = excerptLines;
    }

    public int ExitCode => _process.HasExited ? _process.ExitCode : -1;

    public bool HasExited => _process.HasExited;

    public string[] Excerpt() => _tail.ToArray();

    public static ChildProcess Start(
        ProcessStartInfo startInfo, string stdoutPath, string stderrPath,
        int maxBytes, int excerptLines, Action<string> onLogLine)
    {
        var process = Process.Start(startInfo)
                      ?? throw new InvalidOperationException("Unable to start the Lean Launcher child process.");
        var instance = new ChildProcess(process, maxBytes, excerptLines);
        instance._stdoutCapture = instance.CaptureAsync(process.StandardOutput, stdoutPath, onLogLine);
        instance._stderrCapture = instance.CaptureAsync(process.StandardError, stderrPath, onLogLine);
        return instance;
    }

    public async Task<int> WaitAsync()
    {
        await _process.WaitForExitAsync().ConfigureAwait(false);
        await Task.WhenAll(_stdoutCapture, _stderrCapture).ConfigureAwait(false);
        // Reap explicitly: WaitForExit releases the OS process handle so no zombie remains after
        // cancel, timeout or normal exit.
        _process.WaitForExit();
        return ExitCode;
    }

    /// <summary>Idempotent process-tree kill. Descendants are killed before the parent is reaped.</summary>
    public void KillTree()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // The child finished between the check and the kill; the wait below still reaps it.
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Already gone; WaitForExit below reaps the handle if one remains.
        }
        _process.WaitForExit();
    }

    private async Task CaptureAsync(StreamReader reader, string path, Action<string> onLogLine)
    {
        using (reader)
        using (var file = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read),
                   new UTF8Encoding(false)))
        {
            long written = 0;
            string line;
            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
            {
                AppendTail(line);
                onLogLine?.Invoke(line);
                if (written < _maxBytes)
                {
                    var allowed = (int)Math.Min(_maxBytes - written, Encoding.UTF8.GetByteCount(line) + 1);
                    var text = line.Length <= allowed ? line : line[..Math.Max(0, allowed - 1)];
                    await file.WriteLineAsync(text).ConfigureAwait(false);
                    written += Math.Min(_maxBytes - written, Encoding.UTF8.GetByteCount(text) + 1);
                }
            }
        }
    }

    private void AppendTail(string line)
    {
        if (line.Length > 512)
        {
            line = line[..512] + "…";
        }
        _tail.Enqueue(line);
        while (_tail.Count > _excerptLines && _tail.TryDequeue(out _))
        {
        }
    }

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited)
            {
                KillTree();
            }
        }
        finally
        {
            _process.Dispose();
        }
    }
}
