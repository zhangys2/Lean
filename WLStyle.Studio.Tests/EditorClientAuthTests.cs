#nullable enable
using System.Diagnostics;
using NUnit.Framework;

namespace QuantConnect.WLStyle.Studio.Tests;

[TestFixture]
public sealed class EditorClientAuthTests
{
    [Test]
    public async Task EditorAnnouncesAuthRequiredThenMountsAfterLoginWithoutQueryFixtureMode()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Ignore("The Node-based DOM and Monaco harness is Linux-only.");
            return;
        }

        var testRoot = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "WLStyle.Studio.Tests"));
        var studioRoot = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "WLStyle.Studio"));
        var start = new ProcessStartInfo("node")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        // PR4: the old shell (js/shell.js) that retried the mount after login is removed; the
        // smoke now drives the retained shared editor module directly, the way a host page
        // mounts it.
        start.ArgumentList.Add(Path.Combine(testRoot, "editor-mount-auth-smoke.mjs"));
        start.ArgumentList.Add(Path.Combine(studioRoot, "wwwroot", "editor", "editor.js"));
        start.ArgumentList.Add(Path.Combine(studioRoot, "wwwroot", "js", "api.js"));

        using var process = Process.Start(start)
            ?? throw new AssertionException("Unable to start Node for the editor auth test.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new AssertionException("The editor auth test exceeded its 15-second timeout.");
        }

        Assert.That(process.ExitCode, Is.Zero,
            $"Editor auth test failed. stdout: {await stdout}; stderr: {await stderr}");
    }
}
