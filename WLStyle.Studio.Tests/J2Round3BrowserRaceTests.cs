using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio;
using QuantConnect.WLStyle.Studio.Backtests;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Tests.Optimizations;

[TestFixture, NonParallelizable]
public sealed class J2Round3BrowserRaceTests
{
    [TestCase(false, "login")]
    [TestCase(true, "login")]
    [TestCase(false, "late-auth")]
    [TestCase(false, "tab-refresh")]
    [TestCase(false, "overlap-refresh")]
    public async Task RemoteOptimizerRequestRacesAreOrdered(bool populated, string scenario)
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("Remote Chromium smoke requires Linux.");
        var chromium = Environment.GetEnvironmentVariable("CHROME_BIN") ?? "/snap/bin/chromium";
        if (!File.Exists(chromium)) Assert.Inconclusive("chromium not found: set CHROME_BIN");
        if (!await J2Round2TestHost.ChromiumAvailable(chromium))
            Assert.Inconclusive("Chromium cannot run in this host.");

        var roots = J2Round2TestHost.NewRemoteOptimizerRoots(populated);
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
            driver.ArgumentList.Add(app.Urls.First().TrimEnd('/') + "/");
            driver.ArgumentList.Add(populated ? "j2-populated-optimizer" : "");
            driver.ArgumentList.Add(scenario);
            driver.Environment["J2_STUDIO_CREDENTIAL"] = credential;
            using var node = Process.Start(driver) ?? throw new InvalidOperationException("Could not start Node driver.");
            var nodeStdout = node.StandardOutput.ReadToEndAsync();
            var nodeStderr = node.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            try
            {
                await node.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                node.Kill(entireProcessTree: true);
                await node.WaitForExitAsync();
                throw new AssertionException($"Remote Chromium scenario '{scenario}' exceeded its 45-second timeout.");
            }
            var stdout = await nodeStdout;
            var stderr = await nodeStderr;
            Assert.That(node.ExitCode, Is.Zero, $"Node driver failed for {scenario}.\nstdout:\n{stdout}\nstderr:\n{stderr}");
            StringAssert.Contains($"remote optimizer scenario passed: {scenario}", stdout);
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
