using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio;
using QuantConnect.WLStyle.Studio.Backtests;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Tests.Optimizations;

[TestFixture]
public sealed class J2FixtureStartupTests
{
    [Test]
    public async Task FixtureModeLoadsSampleWithoutResultSelection()
    {
        var chromium = Environment.GetEnvironmentVariable("CHROME_BIN") ?? "/snap/bin/chromium";
        { if (!File.Exists(chromium)) Assert.Inconclusive("chromium not found: set CHROME_BIN"); if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run in this host; the Node DOM-stub test covers the loader."); }

        var roots = BacktestTestSupport.NewScratch("j2-fixture-startup");
        await using var app = J2Round2TestHost.CreateApp(roots, new Dictionary<string, string>());
        await app.StartAsync();
        var result = await DumpDom(chromium, app.Urls.First().TrimEnd('/') + "/?fixture=1");
        Assert.That(result.ExitCode, Is.Zero, result.Stderr);
        StringAssert.Contains("Fixture mode — reading fixtures/sample-result-v1.json", result.Stdout);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> DumpDom(string chromium, string url)
    {
        var start = new ProcessStartInfo
        {
            FileName = chromium,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add("--headless");
        start.ArgumentList.Add("--no-sandbox");
        start.ArgumentList.Add("--disable-gpu");
        start.ArgumentList.Add("--virtual-time-budget=10000");
        start.ArgumentList.Add("--dump-dom");
        start.ArgumentList.Add(url);
        using var browser = ChromiumProcessGroup.Start(start);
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
            throw new AssertionException("Fixture startup Chromium exceeded its 20-second timeout.");
        }
        var output = ChromiumProcessGroup.ReadOutputAndErrorAfterExit(browser, stdout, stderr);
        return (browser.ExitCode, output.Stdout, output.Stderr);
    }
}

[TestFixture, NonParallelizable]
public sealed class J2RemoteOptimizerAuthTests
{
    [Test]
    public async Task OptimizerHashSurvivesSignInWithoutSelectedResult()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("Remote Chromium smoke requires Linux.");
        var chromium = Environment.GetEnvironmentVariable("CHROME_BIN") ?? "/snap/bin/chromium";
        { if (!File.Exists(chromium)) Assert.Inconclusive("chromium not found: set CHROME_BIN"); if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run in this host; the Node DOM-stub test covers the loader."); }

        var roots = J2Round2TestHost.NewRemoteOptimizerRoots(Environment.GetEnvironmentVariable("J2_STUDIO_POPULATED") != "false");
        var scratch = Path.GetDirectoryName(roots.Lean)!;
        var previousLoopback = StudioBinding.AllowLoopbackInRemoteMode;
        StudioBinding.AllowLoopbackInRemoteMode = true;
        Microsoft.AspNetCore.Builder.WebApplication app = null;
        Process browser = null;
        var appStarted = false;
        Task<string> browserStdout = null;
        Task<string> browserStderr = null;
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var overrides = new Dictionary<string, string>
            {
                ["Studio:Port"] = port.ToString(),
                ["Studio:RemoteAccessEnabled"] = "true",
                ["Studio:RemoteBind"] = "127.0.0.2",
                ["Studio:CredentialPath"] = Path.Combine(scratch, "state", "credential"),
                ["Studio:AllowedOrigins:0"] = $"http://127.0.0.2:{port}"
            };
            app = J2Round2TestHost.CreateApp(roots, overrides);
            await app.StartAsync();
            appStarted = true;
            var credential = app.Services.GetRequiredService<RemoteCredentialStore>().Credential;
            var profile = Path.Combine(scratch, "chromium-profile");
            Directory.CreateDirectory(profile);
            var start = new ProcessStartInfo
            {
                FileName = chromium,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            start.ArgumentList.Add("--headless");
            start.ArgumentList.Add("--no-sandbox");
            start.ArgumentList.Add("--disable-gpu");
            start.ArgumentList.Add("--remote-debugging-address=127.0.0.1");
            start.ArgumentList.Add("--remote-debugging-port=0");
            start.ArgumentList.Add($"--user-data-dir={profile}");
            start.ArgumentList.Add("about:blank");
            browser = ChromiumProcessGroup.Start(start);
            browserStdout = browser.StandardOutput.ReadToEndAsync();
            browserStderr = browser.StandardError.ReadToEndAsync();
            var activePort = Path.Combine(profile, "DevToolsActivePort");
            await BacktestTestSupport.WaitForFile(activePort, 15);
            var devtoolsPort = File.ReadLines(activePort).First();

            var driver = new ProcessStartInfo
            {
                FileName = "node",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            driver.ArgumentList.Add(Path.Combine(ResultsTestSupport.TestsDirectory, "J2RemoteOptimizerDriver.mjs"));
            driver.ArgumentList.Add(devtoolsPort);
            { driver.ArgumentList.Add(app.Urls.First().TrimEnd('/') + "/"); driver.ArgumentList.Add(Environment.GetEnvironmentVariable("J2_STUDIO_POPULATED") != "false" ? "j2-populated-optimizer" : ""); }
            driver.Environment["J2_STUDIO_CREDENTIAL"] = credential;
            using var node = Process.Start(driver) ?? throw new InvalidOperationException("Could not start Node driver.");
            var nodeStdout = node.StandardOutput.ReadToEndAsync();
            var nodeStderr = node.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            try
            {
                await node.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                node.Kill(entireProcessTree: true);
                await node.WaitForExitAsync();
                throw new AssertionException("Remote optimizer Chromium driver exceeded its 35-second timeout.");
            }
            var stdout = await nodeStdout;
            var stderr = await nodeStderr;
            Assert.That(node.ExitCode, Is.Zero, $"Node driver failed.\nstdout:\n{stdout}\nstderr:\n{stderr}");
            StringAssert.Contains("remote optimizer login passed", stdout);
        }
        finally
        {
            if (browser != null)
            {
                ChromiumProcessGroup.Kill(browser);
                ChromiumProcessGroup.ReadOutputAndErrorAfterExit(browser, browserStdout!, browserStderr!);
                browser.Dispose();
            }
            if (app != null)
            {
                if (appStarted) await app.StopAsync();
                await app.DisposeAsync();
            }
            StudioBinding.AllowLoopbackInRemoteMode = previousLoopback;
            if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
        }
    }
}

[TestFixture, NonParallelizable]
public sealed class J2ActiveProjectionFallbackTests
{
    [Test]
    public async Task ActiveProjectionFallbackUsesTerminalStateAfterCommit()
    {
        var roots = BacktestTestSupport.NewScratch("j2-active-projection-fallback");
        await using var host = await BacktestHostFixture.StartAsync(roots);
        var coordinator = host.Services.GetRequiredService<RunCoordinator>();
        var probe = typeof(RunView).GetProperty("ProjectionProbe",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Public);
        Assert.That(probe, Is.Not.Null, "ProjectionProbe seam missing on this build");

        var commitWaiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCommit = new ManualResetEventSlim();
        var projectionEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProjection = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.LockedGate = name =>
        {
            if (name == "commit-wait")
            {
                commitWaiting.TrySetResult(true);
                if (!releaseCommit.Wait(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException("commit-wait release timed out");
            }
        };

        string id = null;
        Task<HttpResponseMessage> listTask = null;
        try
        {
            id = await Start(host, BacktestTestSupport.Settings());
            await commitWaiting.Task.WaitAsync(TimeSpan.FromSeconds(20));
            probe.SetValue(null, new Action<RunManifest>(manifest =>
            {
                if (manifest.Id != id) return;
                projectionEntered.TrySetResult(true);
                releaseProjection.Task.GetAwaiter().GetResult();
                throw new UnauthorizedAccessException("forced active projection failure");
            }));

            listTask = host.Client.GetAsync("/api/runs");
            await projectionEntered.Task.WaitAsync(TimeSpan.FromSeconds(20));
            releaseCommit.Set();
            probe.SetValue(null, null);
            var terminal = await BacktestTestSupport.WaitForTerminal(host, id, 30);
            Assert.That(terminal.Status, Is.EqualTo(RunStatus.Completed), terminal.FailureCode);
            releaseProjection.TrySetResult(true);

            using var response = await listTask;
            var text = await response.Content.ReadAsStringAsync();
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), text);
            using var document = JsonDocument.Parse(text);
            var row = document.RootElement.EnumerateArray()
                .Single(entry => entry.GetProperty("id").GetString() == id);
            Assert.That(row.GetProperty("status").GetString(), Is.EqualTo(RunStatus.Failed));
            Assert.That(row.GetProperty("failureCode").GetString(), Is.EqualTo("projection-failed"));
        }
        finally
        {
            releaseCommit.Set();
            releaseProjection.TrySetResult(true);
            probe.SetValue(null, null);
            releaseCommit.Dispose();
        }
    }

    private static async Task<string> Start(BacktestHostFixture host, object body)
    {
        using var response = await host.PostAsync("/api/backtests", body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Accepted), text);
        using var started = JsonDocument.Parse(text);
        return started.RootElement.GetProperty("id").GetString()!;
    }
}


internal static class J2Round2TestHost { public static Microsoft.AspNetCore.Builder.WebApplication CreateApp(
    BacktestRoots roots, Dictionary<string, string> overrides)
{
    var values = BacktestTestSupport.BaseConfig(roots);
    foreach (var (key, value) in overrides) values[key] = value;
    var contentRoot = Path.Combine(BacktestTestSupport.RepoRoot, "WLStyle.Studio");
    var builder = StudioHost.CreateBuilder(Array.Empty<string>(), contentRoot);
    foreach (var (key, value) in values) builder.Configuration[key] = value;
    return StudioHost.Build(builder);
}
    public static BacktestRoots NewRemoteOptimizerRoots(bool populated)
    {
        var roots = BacktestTestSupport.NewScratch("j2-remote-optimizer");
        if (populated) OptimizerFixture.StageRealGrid(roots.Results, "j2-populated-optimizer");
        return roots;
    }
    public static async Task<bool> ChromiumAvailable(string chromium)
    {
        var start = new ProcessStartInfo { FileName = chromium, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add("--version");
        using var process = Process.Start(start);
        if (process == null) return false;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            return false;
        }
        await Task.WhenAll(stdout, stderr);
        return process.ExitCode == 0;
    }
}
