using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;
using QuantConnect.WLStyle.Studio.Tests.Optimizations;
using WLStyle.Studio.Editor;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// M3 PR3 browser tests for the workspace page. Each test starts the real host in-process
/// (wwwroot served from this worktree), headless Chromium with the DevTools protocol, and the
/// node driver (WorkspacePageDriver.mjs), which clicks and types like a user. Runs compile with
/// the real dotnet and execute through the gate fixture launcher; a stager task publishes a
/// deterministic rich result tree into the run folder and releases the gate, so the page shows
/// real summary, positions, by-symbol, distribution and chart data. Requires the Release
/// solution built and CHROME_BIN; otherwise the tests are inconclusive.
/// </summary>
[TestFixture, NonParallelizable]
public sealed class WorkspacePageBrowserTests
{
    private const string AlphaSource = "namespace WorkspaceStrategies\n" +
        "{\n" +
        "    public sealed class Alpha\n" +
        "    {\n" +
        "        public int Value() => 1;\n" +
        "    }\n" +
        "}\n";

    private const string BetaSource = "namespace WorkspaceStrategies\n" +
        "{\n" +
        "    public sealed class Beta\n" +
        "    {\n" +
        "        public int Value() => 2;\n" +
        "    }\n" +
        "}\n";

    // The deterministic result tree the stager publishes into a held run folder: six closed
    // trades over three symbols (three wins, two losses, one flat; net 24.5), a seven-point
    // equity curve and one small valid SPY chart artifact.
    private const string StagedResultJson = """
        {
          "State": { "Name": "PageStrategy", "Status": "Completed",
            "StartTime": "2013-10-07T13:31:00Z", "EndTime": "2013-10-07T20:00:00Z" },
          "AlgorithmConfiguration": { "StartDate": "2013-10-07", "EndDate": "2013-10-07",
            "AccountCurrency": "USD", "Parameters": {} },
          "Statistics": {
            "Start Equity": "100000", "End Equity": "100024.5",
            "WL_NetProfit": "24.5", "WL_NetProfitPct": "0.000245",
            "WL_APR": "0.061", "WL_MaxDrawdown": "-13.0", "WL_MaxDrawdownPct": "-0.00013",
            "WL_MaxDrawdownMagnitudePct": "0.00013", "WL_RecoveryFactor": "1.88",
            "WL_ProfitFactor": "2.88", "WL_GrossProfit": "37.5", "WL_GrossLoss": "-13.0",
            "WL_SharpeRatio": "1.5", "WL_SortinoRatio": "2.1", "WL_WinRatePct": "50",
            "WL_AvgProfitPct": "0.43", "WL_AvgBarsHeld": "2.17", "WL_ExposurePct": "12.5",
            "WL_TradeCount": "6", "WL_WinningTradeCount": "3", "WL_LosingTradeCount": "2",
            "WL_BreakEvenTradeCount": "1", "WL_NsfCount": "0"
          },
          "RuntimeStatistics": {},
          "TotalPerformance": { "ClosedTrades": [] }
        }
        """;

    private const string StagedTradesJson = """
        [
          { "Symbol": "SPY R735QTJ8XC9X", "Direction": "Long", "EntryTimeUtc": "2013-10-07T13:32:00Z",
            "ExitTimeUtc": "2013-10-07T13:34:00Z", "EntryPrice": 100.0, "ExitPrice": 110.0,
            "EntryBasis": 100.0, "Quantity": 1, "NetProfit": 10.0, "ReturnPercent": 1.0,
            "Fees": 1.0, "BarsHeld": 2 },
          { "Symbol": "SPY R735QTJ8XC9X", "Direction": "Long", "EntryTimeUtc": "2013-10-07T13:35:00Z",
            "ExitTimeUtc": "2013-10-07T13:38:00Z", "EntryPrice": 110.0, "ExitPrice": 105.0,
            "EntryBasis": 110.0, "Quantity": 1, "NetProfit": -5.0, "ReturnPercent": -0.5,
            "Fees": 1.0, "BarsHeld": 3 },
          { "Symbol": "SPY R735QTJ8XC9X", "Direction": "Short", "EntryTimeUtc": "2013-10-07T13:39:00Z",
            "ExitTimeUtc": "2013-10-07T13:40:00Z", "EntryPrice": 105.0, "ExitPrice": 97.5,
            "EntryBasis": 105.0, "Quantity": 1, "NetProfit": 7.5, "ReturnPercent": 0.75,
            "Fees": 1.0, "BarsHeld": 1 },
          { "Symbol": "QQQ R735QTJ8XC9X", "Direction": "Long", "EntryTimeUtc": "2013-10-07T13:41:00Z",
            "ExitTimeUtc": "2013-10-07T13:45:00Z", "EntryPrice": 50.0, "ExitPrice": 70.0,
            "EntryBasis": 50.0, "Quantity": 1, "NetProfit": 20.0, "ReturnPercent": 2.0,
            "Fees": 2.0, "BarsHeld": 4 },
          { "Symbol": "QQQ R735QTJ8XC9X", "Direction": "Long", "EntryTimeUtc": "2013-10-07T13:46:00Z",
            "ExitTimeUtc": "2013-10-07T13:48:00Z", "EntryPrice": 70.0, "ExitPrice": 62.0,
            "EntryBasis": 70.0, "Quantity": 1, "NetProfit": -8.0, "ReturnPercent": -0.8,
            "Fees": 2.0, "BarsHeld": 2 },
          { "Symbol": "IWM R735QTJ8XC9X", "Direction": "Long", "EntryTimeUtc": "2013-10-07T13:49:00Z",
            "ExitTimeUtc": "2013-10-07T13:50:00Z", "EntryPrice": 80.0, "ExitPrice": 80.0,
            "EntryBasis": 80.0, "Quantity": 1, "NetProfit": 0.0, "ReturnPercent": 0.0,
            "Fees": 1.0, "BarsHeld": 1 }
        ]
        """;

    private const string StagedCurveJson = """
        [
          { "TimeUtc": "2013-10-07T13:31:00Z", "Equity": 100000.0, "Drawdown": 0.0, "DrawdownPercent": 0 },
          { "TimeUtc": "2013-10-07T13:34:00Z", "Equity": 100010.0, "Drawdown": 0.0, "DrawdownPercent": 0 },
          { "TimeUtc": "2013-10-07T13:38:00Z", "Equity": 100005.0, "Drawdown": -5.0, "DrawdownPercent": -0.00005 },
          { "TimeUtc": "2013-10-07T13:40:00Z", "Equity": 100012.5, "Drawdown": 0.0, "DrawdownPercent": 0 },
          { "TimeUtc": "2013-10-07T13:45:00Z", "Equity": 100032.5, "Drawdown": 0.0, "DrawdownPercent": 0 },
          { "TimeUtc": "2013-10-07T13:48:00Z", "Equity": 100024.5, "Drawdown": -8.0, "DrawdownPercent": -0.00008 },
          { "TimeUtc": "2013-10-07T13:50:00Z", "Equity": 100024.5, "Drawdown": 0.0, "DrawdownPercent": 0 }
        ]
        """;

    private const string StagedChartJson = """
        {
          "schemaVersion": 1, "status": "complete", "symbol": "SPY",
          "symbolId": "SPY R735QTJ8XC9X", "keyIdentity": "SPY R735QTJ8XC9X",
          "resolution": "Minute", "warmupBars": 0,
          "range": { "startLocal": "2013-10-07T09:31:00-04:00", "endLocal": "2013-10-07T09:34:00-04:00",
            "timeZone": "America/New_York", "bucketSpanTicks": 600000000 },
          "budget": { "maxBars": 2000, "maxMarkers": 500, "maxIndicators": 4000, "maxPoints": 10000,
            "maxBytes": 2097152, "usedPoints": 8, "usedBytes": 2048, "barCount": 4,
            "markerCount": 2, "indicatorCount": 0 },
          "truncations": [],
          "bars": [
            { "timeLocal": "2013-10-07T09:31:00-04:00", "timeUtc": "2013-10-07T13:31:00Z",
              "open": "100.0", "high": "101.0", "low": "99.0", "close": "100.0",
              "volume": "1000", "fillForward": false, "sourceBars": 1 },
            { "timeLocal": "2013-10-07T09:32:00-04:00", "timeUtc": "2013-10-07T13:32:00Z",
              "open": "101.0", "high": "102.0", "low": "100.0", "close": "101.0",
              "volume": "1000", "fillForward": false, "sourceBars": 1 },
            { "timeLocal": "2013-10-07T09:33:00-04:00", "timeUtc": "2013-10-07T13:33:00Z",
              "open": "102.0", "high": "103.0", "low": "101.0", "close": "102.0",
              "volume": "1000", "fillForward": false, "sourceBars": 1 },
            { "timeLocal": "2013-10-07T09:34:00-04:00", "timeUtc": "2013-10-07T13:34:00Z",
              "open": "110.0", "high": "111.0", "low": "109.0", "close": "110.0",
              "volume": "1000", "fillForward": false, "sourceBars": 1 }
          ],
          "markers": [
            { "timeLocal": "2013-10-07T09:32:00-04:00", "timeUtc": "2013-10-07T13:32:00Z",
              "orderId": 1, "eventId": 2, "symbol": "SPY", "side": "Buy", "quantity": 1,
              "fillPrice": "100.0", "fillPriceCurrency": "USD", "orderType": "Market",
              "status": "Filled", "tag": "fixture entry", "fee": 1, "feeCurrency": "USD",
              "bucketLocal": "2013-10-07T09:32:00-04:00", "attachment": "nearest" },
            { "timeLocal": "2013-10-07T09:34:00-04:00", "timeUtc": "2013-10-07T13:34:00Z",
              "orderId": 2, "eventId": 2, "symbol": "SPY", "side": "Sell", "quantity": -1,
              "fillPrice": "110.0", "fillPriceCurrency": "USD", "orderType": "Market",
              "status": "Filled", "tag": "fixture exit", "fee": 1, "feeCurrency": "USD",
              "bucketLocal": "2013-10-07T09:34:00-04:00", "attachment": "nearest" }
          ],
          "indicators": []
        }
        """;

    private static string RealDotnet()
    {
        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet");
        return Path.Combine(dotnetRoot, "dotnet");
    }

    private static string Chromium()
    {
        var chromium = Environment.GetEnvironmentVariable("CHROME_BIN") ?? "/snap/bin/chromium";
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("Workspace page browser tests require Linux.");
        if (!File.Exists(chromium)) Assert.Inconclusive("chromium not found: set CHROME_BIN");
        if (!File.Exists(RealDotnet())) Assert.Inconclusive("real dotnet not found: " + RealDotnet());
        foreach (var name in new[]
                 {
                     "QuantConnect.Algorithm.WLStyle.dll", "QuantConnect.Algorithm.Framework.dll",
                     "QuantConnect.Algorithm.dll", "QuantConnect.Common.dll", "QuantConnect.Indicators.dll"
                 })
        {
            if (!File.Exists(Path.Combine(BacktestTestSupport.RepoRoot, "Launcher", "bin", "Release", name)))
            {
                Assert.Inconclusive("Release solution not built: missing " + name);
            }
        }
        return chromium;
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static Dictionary<string, string> PageOverrides(BacktestRoots roots, int port, string launcher)
    {
        WorkspaceRunApiTests.AddRunReferences(roots, real: true);
        var overrides = WorkspaceRunApiTests.EditorOverrides(roots, RealDotnet());
        overrides["Studio:Editor:TimeoutSeconds"] = "300";
        overrides["Studio:Port"] = port.ToString();
        overrides["Studio:AllowedOrigins:0"] = $"http://127.0.0.1:{port}";
        overrides["Studio:Backtests:LauncherAssembly"] = launcher;
        overrides["Studio:Backtests:TimeoutSeconds"] = "120";
        return overrides;
    }

    /// <summary>Publishes the staged result tree into a held run folder and releases the gate.</summary>
    private static void StageRichResult(string runDirectory)
    {
        var storage = Path.Combine(runDirectory, "storage", "wl-scorecard");
        var charts = Path.Combine(runDirectory, "storage", "wl-studio-chart");
        Directory.CreateDirectory(storage);
        Directory.CreateDirectory(charts);
        File.WriteAllText(Path.Combine(runDirectory, "result.json"), StagedResultJson);
        File.WriteAllText(Path.Combine(runDirectory, "result-summary.json"), StagedResultJson);
        File.WriteAllText(Path.Combine(storage, "equity-drawdown.json"), StagedCurveJson);
        File.WriteAllText(Path.Combine(storage, "closed-trades.json"), StagedTradesJson);
        File.WriteAllText(Path.Combine(storage, "nsf-positions.json"), "[]");
        File.WriteAllText(Path.Combine(charts, "SPY_R735QTJ8XC9X.json"), StagedChartJson);
    }

    private static async Task RunStagerAsync(string resultsRoot, CancellationToken cancellation)
    {
        var staged = new HashSet<string>(StringComparer.Ordinal);
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                foreach (var directory in Directory.GetDirectories(resultsRoot))
                {
                    var id = Path.GetFileName(directory);
                    if (staged.Contains(id)) continue;
                    if (!File.Exists(Path.Combine(directory, "ready"))) continue;
                    if (File.Exists(Path.Combine(directory, "release"))) continue;
                    StageRichResult(directory);
                    File.WriteAllText(Path.Combine(directory, "parent-first"), "1");
                    File.WriteAllText(Path.Combine(directory, "release"), "1");
                    staged.Add(id);
                }
            }
            catch (IOException)
            {
                // The run folder may be mid-write; the next pass sees it complete.
            }
            await Task.Delay(100, cancellation).ConfigureAwait(false);
        }
    }

    /// <summary>One host + Chromium + optional run stager for a test.</summary>
    private sealed class PageSession : IAsyncDisposable
    {
        private readonly BacktestRoots _roots;
        private readonly Dictionary<string, string> _overrides;
        private readonly int _port;
        private WebApplication _app;
        private readonly Process _browser;
        private readonly Task<string> _browserOut;
        private readonly Task<string> _browserErr;
        private readonly CancellationTokenSource _stagerCts = new();
        private readonly Task _stager;

        private PageSession(BacktestRoots roots, Dictionary<string, string> overrides, int port,
            WebApplication app, Process browser, Task<string> browserOut, Task<string> browserErr,
            string devToolsPort, bool stageRuns)
        {
            _roots = roots;
            _overrides = overrides;
            _port = port;
            _app = app;
            _browser = browser;
            _browserOut = browserOut;
            _browserErr = browserErr;
            DevToolsPort = devToolsPort;
            BaseUrl = $"http://127.0.0.1:{port}";
            _stager = stageRuns
                ? Task.Run(() => RunStagerAsync(roots.Results, _stagerCts.Token))
                : Task.CompletedTask;
        }

        public string BaseUrl { get; }
        public string DevToolsPort { get; }

        public static async Task<PageSession> StartAsync(BacktestRoots roots, string chromium,
            string launcher, bool stageRuns)
        {
            var port = FreePort();
            var overrides = PageOverrides(roots, port, launcher);
            var app = J2Round2TestHost.CreateApp(roots, overrides);
            await app.StartAsync();
            var profile = Path.Combine(WorkspaceRunApiTests.ScratchParent(roots), "chromium-profile");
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
            start.ArgumentList.Add("--disable-dev-shm-usage");
            start.ArgumentList.Add("--remote-debugging-address=127.0.0.1");
            start.ArgumentList.Add("--remote-debugging-port=0");
            start.ArgumentList.Add($"--user-data-dir={profile}");
            start.ArgumentList.Add("about:blank");
            var browser = ChromiumProcessGroup.Start(start);
            var browserOut = browser.StandardOutput.ReadToEndAsync();
            var browserErr = browser.StandardError.ReadToEndAsync();
            var activePort = Path.Combine(profile, "DevToolsActivePort");
            await BacktestTestSupport.WaitForFile(activePort, 15);
            var devToolsPort = File.ReadLines(activePort).First();
            return new PageSession(roots, overrides, port, app, browser, browserOut, browserErr,
                devToolsPort, stageRuns);
        }

        /// <summary>Stops the host and starts a fresh one on the same port and roots.</summary>
        public async Task RestartAppAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            _app = J2Round2TestHost.CreateApp(_roots, _overrides);
            await _app.StartAsync();
        }

        public async Task<string> RunDriverAsync(string scenario, int timeoutSeconds, params string[] extraArgs)
        {
            var driver = new ProcessStartInfo
            {
                FileName = "node",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            driver.ArgumentList.Add(Path.Combine(ResultsTestSupport.TestsDirectory, "WorkspacePageDriver.mjs"));
            driver.ArgumentList.Add(DevToolsPort);
            driver.ArgumentList.Add(BaseUrl);
            driver.ArgumentList.Add(scenario);
            foreach (var arg in extraArgs) driver.ArgumentList.Add(arg);
            using var node = Process.Start(driver) ?? throw new InvalidOperationException("Could not start Node driver.");
            var nodeOut = node.StandardOutput.ReadToEndAsync();
            var nodeErr = node.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            try
            {
                await node.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                node.Kill(entireProcessTree: true);
                await node.WaitForExitAsync();
                throw new AssertionException(
                    $"Workspace page scenario '{scenario}' exceeded its {timeoutSeconds}s timeout.\nstdout:\n{await nodeOut}\nstderr:\n{await nodeErr}");
            }
            var stdout = await nodeOut;
            var stderr = await nodeErr;
            Assert.That(node.ExitCode, Is.Zero,
                $"Node driver failed for {scenario}.\nstdout:\n{stdout}\nstderr:\n{stderr}");
            StringAssert.Contains($"scenario passed: {scenario}", stdout);
            return stdout;
        }

        public async ValueTask DisposeAsync()
        {
            _stagerCts.Cancel();
            try { await _stager; } catch (OperationCanceledException) { }
            _stagerCts.Dispose();
            ChromiumProcessGroup.Kill(_browser);
            ChromiumProcessGroup.ReadOutputAndErrorAfterExit(_browser, _browserOut, _browserErr);
            _browser.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    [Test]
    public async Task PageFlowCreateEditRunResultsOutdatedAndKeyboard()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-flow");
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: true);
        await session.RunDriverAsync("page-flow", 420);
    }

    [Test]
    public async Task UnsavedEditsSurviveSwitchingAndSaveConflictKeepsThem()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-unsaved");
        File.WriteAllText(Path.Combine(roots.Strategy, "Alpha.cs"), AlphaSource);
        File.WriteAllText(Path.Combine(roots.Strategy, "Beta.cs"), BetaSource);
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: false);
        await session.RunDriverAsync("unsaved-switch", 180);
    }

    [Test]
    public async Task CompileErrorLandsOnTheLineAndStartsNoRun()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-compile-error");
        File.WriteAllText(Path.Combine(roots.Strategy, "PageStrategy.cs"), StrategyTemplate.Create("PageStrategy"));
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: false);
        await session.RunDriverAsync("compile-error", 240);
    }

    [Test]
    public async Task CancelStopsARunningRun()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-cancel");
        File.WriteAllText(Path.Combine(roots.Strategy, "PageStrategy.cs"), StrategyTemplate.Create("PageStrategy"));
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: false);
        await session.RunDriverAsync("cancel", 300);
    }

    [Test]
    public async Task RenameKeepsRunsAndRecordedSourceRestoresAsNewCopy()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-rename");
        File.WriteAllText(Path.Combine(roots.Strategy, "PageStrategy.cs"), StrategyTemplate.Create("PageStrategy"));
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: true);
        await session.RunDriverAsync("rename-restore", 360);
    }

    [Test]
    public async Task ReloadAndServerRestartKeepTheRuns()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-restart");
        File.WriteAllText(Path.Combine(roots.Strategy, "PageStrategy.cs"), StrategyTemplate.Create("PageStrategy"));
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: true);
        await session.RunDriverAsync("reload-restart", 360, "before");
        await session.RestartAppAsync();
        await session.RunDriverAsync("reload-restart", 120, "after");
    }

    [Test]
    public async Task LateAnswersFromThePreviousStrategyNeverPaint()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-late");
        File.WriteAllText(Path.Combine(roots.Strategy, "Alpha.cs"), AlphaSource);
        File.WriteAllText(Path.Combine(roots.Strategy, "Beta.cs"), BetaSource);
        var settingsDirectory = Path.Combine(roots.Strategy, ".studio", "strategies");
        Directory.CreateDirectory(settingsDirectory);
        File.WriteAllText(Path.Combine(settingsDirectory, "Alpha.cs.json"),
            """{"id": "0123456789abcdef0123456789abcdef", "settings": {"startingCapital": 11111}}""");
        File.WriteAllText(Path.Combine(settingsDirectory, "Beta.cs.json"),
            """{"id": "fedcba9876543210fedcba9876543210", "settings": {"startingCapital": 54321}}""");
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: false);
        await session.RunDriverAsync("late-answers", 180);
    }

    [Test]
    public async Task ScreenshotsEveryTabAtBothWidthsOnlyWhenRequested()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-shots");
        File.WriteAllText(Path.Combine(roots.Strategy, "PageStrategy.cs"), StrategyTemplate.Create("PageStrategy"));
        var shotsDir = Environment.GetEnvironmentVariable("STUDIO_SHOTS_DIR") ?? string.Empty;
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: true);
        await session.RunDriverAsync("screenshots", 360, shotsDir);
        if (shotsDir == string.Empty)
        {
            // Without STUDIO_SHOTS_DIR the driver captures nothing; nothing may appear on disk.
            var scratch = WorkspaceRunApiTests.ScratchParent(roots);
            Assert.IsEmpty(Directory.GetFiles(scratch, "*.png", SearchOption.AllDirectories),
                "without STUDIO_SHOTS_DIR the screenshot test must save nothing");
        }
        else
        {
            // 4 tabs + 5 extra result sub-tabs, at two widths.
            Assert.AreEqual(18, Directory.GetFiles(shotsDir, "*.png").Length,
                "every tab and sub-tab at 1600px and 400px");
        }
    }
}
