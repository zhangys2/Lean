using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio;

namespace QuantConnect.WLStyle.Studio.Tests.Optimizations
{
[TestFixture]
public sealed class J2OptimizerShellTests
{
    private ScratchRoots _scratch;
    private WebApplication _app;

    [SetUp]
    public async Task SetUpAsync()
    {
        _scratch = ResultsTestSupport.NewScratch();
        var wwwroot = Path.GetFullPath(Path.Combine(
            ResultsTestSupport.TestsDirectory, "..", "WLStyle.Studio", "wwwroot"));
        CopyDirectory(wwwroot, Path.Combine(_scratch.ContentRoot, "wwwroot"));
        var builder = StudioHost.CreateBuilder(Array.Empty<string>(), _scratch.ContentRoot);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string>
        {
            ["Studio:Bind"] = "127.0.0.1",
            ["Studio:Port"] = "0",
            ["Studio:RemoteAccessEnabled"] = "false",
            ["Studio:Roots:LeanCheckout"] = _scratch.Lean,
            ["Studio:Roots:StrategyWorkspace"] = _scratch.Strategy,
            ["Studio:Roots:Data"] = _scratch.Data,
            ["Studio:Roots:Results"] = _scratch.Results
        });
        _app = StudioHost.Build(builder);
        await _app.StartAsync();
    }

    [TearDown]
    public async Task TearDownAsync()
    {
        if (_app != null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
        if (_scratch != null && Directory.Exists(_scratch.Parent))
        {
            Directory.Delete(_scratch.Parent, recursive: true);
        }
    }

    [Test]
    public async Task OptimizerPageShowsEmptyReason()
    {
        var chromium = Environment.GetEnvironmentVariable("CHROME_BIN") ?? "/snap/bin/chromium";
        if (!File.Exists(chromium)) Assert.Inconclusive("chromium not found: set CHROME_BIN");
        var psi = new ProcessStartInfo
        {
            FileName = chromium,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("--headless");
        psi.ArgumentList.Add("--no-sandbox");
        psi.ArgumentList.Add("--disable-gpu");
        psi.ArgumentList.Add("--virtual-time-budget=10000");
        psi.ArgumentList.Add("--dump-dom");
        psi.ArgumentList.Add(_app.Urls.First() + "/optimizer/");
        using var browser = ChromiumProcessGroup.Start(psi);
        var stdout = browser.StandardOutput.ReadToEndAsync();
        var stderr = browser.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            await browser.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            ChromiumProcessGroup.Kill(browser);
            throw new AssertionException("The optimizer shell smoke test exceeded its 20-second timeout.");
        }
        var output = ChromiumProcessGroup.ReadOutputAndErrorAfterExit(browser, stdout, stderr);
        var dom = output.Stdout;
        var error = output.Stderr;
        Assert.That(browser.ExitCode, Is.Zero, error);
        StringAssert.Contains("id=\"nav-optimizer\" aria-current=\"page\"", dom);
        StringAssert.Contains("No optimizer output beneath the configured results root.", dom);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.TopDirectoryOnly))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var directory in Directory.GetDirectories(source, "*", SearchOption.TopDirectoryOnly))
        {
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }
}

[TestFixture, NonParallelizable]
public sealed class J2ChromiumDrainTests
{
    private const string NoPublished = "QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4HooksRegressionAlgorithm";

    private static void RunFakeChromiumOnce()
    {
        var start = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("CHROME_BIN"),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var process = ChromiumProcessGroup.Start(start);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(60_000))
        {
            ChromiumProcessGroup.Kill(process);
            Assert.Fail("fake Chromium did not exit within 60 seconds");
        }
        ChromiumProcessGroup.ReadOutputAfterExit(process, stdout, stderr);
    }

    [Test]
    public void ChromiumOutputDrainIsBoundedAfterRootExit()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("The fake Chromium process test is Linux-only.");
        }

        var roots = BacktestTestSupport.NewScratch("p5h4-form-drain");
        var script = Path.Combine(roots.Results, "fake-chromium.sh");
        var pidFile = Path.Combine(roots.Results, "child.pid");
        File.WriteAllText(script,
            "#!/bin/sh\n" +
            "printf '%s\\n' '<div id=\"result\">{\"valid\":true,\"posted\":1,\"body\":{\"strategy\":\"" + NoPublished + "\"}}</div>'\n" +
            "sleep 30 &\n" +
            "printf '%s\\n' \"$!\" > \"$FORM4_DRAIN_PID_FILE\"\n");
        File.SetUnixFileMode(script,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var oldChrome = Environment.GetEnvironmentVariable("CHROME_BIN");
        var oldPidFile = Environment.GetEnvironmentVariable("FORM4_DRAIN_PID_FILE");
        try
        {
            Environment.SetEnvironmentVariable("CHROME_BIN", script);
            Environment.SetEnvironmentVariable("FORM4_DRAIN_PID_FILE", pidFile);
            var failure = Assert.Throws<AssertionException>(RunFakeChromiumOnce);
            StringAssert.Contains("Chromium output streams did not close", failure.Message);
            Assert.That(File.Exists(pidFile), Is.True, "fake Chromium did not write the holder PID");
            var childPid = int.Parse(File.ReadAllText(pidFile));
            // Linux kills the process group; other platforms only guarantee the root process exits.
            try { using var holder = Process.GetProcessById(childPid); Assert.That(holder.WaitForExit(1_000), Is.True, "process-group kill must stop the holder before fallback cleanup"); } catch (ArgumentException) { }
        }
        finally
        {
            Environment.SetEnvironmentVariable("CHROME_BIN", oldChrome);
            Environment.SetEnvironmentVariable("FORM4_DRAIN_PID_FILE", oldPidFile);
            if (File.Exists(pidFile) && int.TryParse(File.ReadAllText(pidFile), out var childPid))
            {
                try
                {
                    using var child = Process.GetProcessById(childPid);
                    if (!child.HasExited)
                    {
                        child.Kill();
                        child.WaitForExit();
                    }
                }
                catch (ArgumentException)
                {
                }
            }
        }
    }
}

}

namespace QuantConnect.WLStyle.Studio.Tests
{
internal static class ChromiumProcessGroup
{
    private const int Sigkill = 9;
    private const int NoSuchProcess = 3;

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);

    public static Process Start(ProcessStartInfo source)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsLinux() ? "setsid" : source.FileName,
            Arguments = source.Arguments,
            WorkingDirectory = source.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = source.CreateNoWindow,
            RedirectStandardInput = source.RedirectStandardInput,
            RedirectStandardOutput = source.RedirectStandardOutput,
            RedirectStandardError = source.RedirectStandardError,
            StandardOutputEncoding = source.StandardOutputEncoding,
            StandardErrorEncoding = source.StandardErrorEncoding
        };

        if (OperatingSystem.IsLinux())
        {
            startInfo.ArgumentList.Add(source.FileName);
        }
        foreach (var argument in source.ArgumentList)
        {
            startInfo.ArgumentList.Add(argument);
        }
        foreach (var (key, value) in source.Environment)
        {
            if (value == null) startInfo.Environment.Remove(key);
            else startInfo.Environment[key] = value;
        }

        return Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start the Chromium process.");
    }

    public static void Kill(Process process)
    {
        if (OperatingSystem.IsLinux())
        {
            if (kill(-process.Id, Sigkill) != 0 &&
                System.Runtime.InteropServices.Marshal.GetLastPInvokeError() != NoSuchProcess)
            {
                throw new System.ComponentModel.Win32Exception(
                    System.Runtime.InteropServices.Marshal.GetLastPInvokeError());
            }
            process.WaitForExit();
            return;
        }

        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
        }
    }

    public static string ReadOutputAfterExit(
        Process process, Task<string> stdout, Task<string> stderr) =>
        ReadOutputAndErrorAfterExit(process, stdout, stderr).Stdout;

    public static (string Stdout, string Stderr) ReadOutputAndErrorAfterExit(
        Process process, Task<string> stdout, Task<string> stderr)
    {
        try
        {
            Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        }
        catch (TimeoutException)
        {
            Kill(process);
            Assert.Fail("Chromium output streams did not close within 2 seconds after the root process exited.");
        }

        return (stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
    }
}
}
