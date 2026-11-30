#nullable enable
using System.Diagnostics;
using NUnit.Framework;

namespace QuantConnect.WLStyle.Studio.Tests;

[TestFixture]
public sealed class EditorClientBufferTests
{
    [TestCase("dirty", TestName = "EditorPreservesPerFileDirtyBuffers")]
    [TestCase("compile-dirty", TestName = "EditorRefusesCompileWithUnsavedBuffers")]
    [TestCase("markers", TestName = "EditorClearsMarkersAndIgnoresFilelessDiagnostics")]
    [TestCase("new-file", TestName = "EditorCreatesNewEmptyFile")]
    public Task EditorClientBehaviorIsStable(string scenario) => RunBehaviorTest(
        "editor-client-buffer-smoke.mjs", scenario);

    [Test]
    public Task EditorReloadReplacesConflictedBufferAndHash() => RunBehaviorTest(
        "editor-client-conflict-reload-smoke.mjs", "reload-conflict");

    [Test]
    public Task EditorReselectingConflictedFileKeepsBannerAndStaleHash() => RunBehaviorTest(
        "editor-client-conflict-reload-smoke.mjs", "reselect-conflict");

    private static async Task RunBehaviorTest(string scriptName, string scenario)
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
        start.ArgumentList.Add("--experimental-default-type=module");
        start.ArgumentList.Add(Path.Combine(testRoot, scriptName));
        start.ArgumentList.Add(Path.Combine(studioRoot, "wwwroot", "editor", "editor.js"));
        start.ArgumentList.Add(scenario);

        using var process = Process.Start(start)
            ?? throw new AssertionException("Unable to start Node for the editor behavior test.");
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
            throw new AssertionException("The editor behavior test exceeded its 15-second timeout.");
        }

        Assert.That(process.ExitCode, Is.Zero,
            $"Editor behavior test failed. stdout: {await stdout}; stderr: {await stderr}");
    }
}
