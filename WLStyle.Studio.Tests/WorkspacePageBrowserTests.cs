using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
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

    /// <summary>A minimal WLStrategyBase strategy that declares no Studio capabilities.</summary>
    private const string PlainStrategySource = "using QuantConnect;\n" +
        "using QuantConnect.Algorithm.WLStyle;\n" +
        "using QuantConnect.Data;\n" +
        "\n" +
        "namespace WorkspaceStrategies\n" +
        "{\n" +
        "    public sealed class PlainStrategy : WLStrategyBase\n" +
        "    {\n" +
        "        public override void Initialize()\n" +
        "        {\n" +
        "            SetStartDate(2013, 10, 7);\n" +
        "            SetEndDate(2013, 10, 11);\n" +
        "            SetCash(100000);\n" +
        "            AddEquity(\"SPY\", Resolution.Minute);\n" +
        "        }\n" +
        "\n" +
        "        protected override void Initialize(BarHistory bars)\n" +
        "        {\n" +
        "        }\n" +
        "\n" +
        "        protected override void Execute(BarHistory bars, int idx)\n" +
        "        {\n" +
        "        }\n" +
        "    }\n" +
        "}\n";

    /// <summary>Writes a strategy's settings file directly (the shape the store serves).</summary>
    private static void WriteSettings(BacktestRoots roots, string path, string id, string settingsJson)
    {
        var directory = Path.Combine(roots.Strategy, ".studio", "strategies");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, path + ".json"),
            "{\"id\": \"" + id + "\", \"settings\": " + settingsJson + "}");
    }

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

    private static string TinyDistributionTrades(string minimum) => $$"""
        [
          { "Symbol": "SPY R735QTJ8XC9X", "Direction": "Long", "EntryTimeUtc": "2013-10-07T13:32:00Z",
            "ExitTimeUtc": "2013-10-07T13:34:00Z", "EntryPrice": 100.0, "ExitPrice": 110.0,
            "EntryBasis": 100.0, "Quantity": 1, "NetProfit": {{minimum}}, "ReturnPercent": {{minimum}},
            "Fees": 0.0, "BarsHeld": 2 },
          { "Symbol": "SPY R735QTJ8XC9X", "Direction": "Long", "EntryTimeUtc": "2013-10-07T13:35:00Z",
            "ExitTimeUtc": "2013-10-07T13:38:00Z", "EntryPrice": 110.0, "ExitPrice": 105.0,
            "EntryBasis": 110.0, "Quantity": 1, "NetProfit": 5.0, "ReturnPercent": 5.0,
            "Fees": 0.0, "BarsHeld": 3 }
        ]
        """;

    /// <summary>The staged trades plus two SPYG trades: a fixture where SPY and SPYG both trade,
    /// so an exact SPY filter and a substring SPY filter are told apart in the browser.</summary>
    private const string StagedTradesWithSpygJson = """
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
          { "Symbol": "SPYG R735QTJ8XC9X", "Direction": "Long", "EntryTimeUtc": "2013-10-07T13:40:30Z",
            "ExitTimeUtc": "2013-10-07T13:42:00Z", "EntryPrice": 60.0, "ExitPrice": 64.0,
            "EntryBasis": 60.0, "Quantity": 1, "NetProfit": 4.0, "ReturnPercent": 0.4,
            "Fees": 1.0, "BarsHeld": 2 },
          { "Symbol": "SPYG R735QTJ8XC9X", "Direction": "Long", "EntryTimeUtc": "2013-10-07T13:43:00Z",
            "ExitTimeUtc": "2013-10-07T13:44:00Z", "EntryPrice": 64.0, "ExitPrice": 62.0,
            "EntryBasis": 64.0, "Quantity": 1, "NetProfit": -2.0, "ReturnPercent": -0.2,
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

    /// <summary>Overrides for a page session whose runs execute on the real local Lean engine
    /// (the launcher and data of the checkout, as WorkspaceRunRealEngineTests uses).</summary>
    private static Dictionary<string, string> RealPageOverrides(BacktestRoots roots, int port)
    {
        var dotnet = RealDotnet();
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Studio:Backtests:LauncherKind"] = "dotnet",
            ["Studio:Backtests:LauncherConfig"] = "Launcher/config.json",
            ["Studio:Backtests:LauncherAssembly"] = "Launcher/bin/Release/QuantConnect.Lean.Launcher.dll",
            ["Studio:Backtests:AlgorithmAssembly"] = "Launcher/bin/Release/QuantConnect.Algorithm.CSharp.dll",
            ["Studio:Backtests:WorkingDirectory"] = "Launcher/bin/Release",
            ["Studio:Backtests:DotnetPath"] = dotnet,
            ["Studio:Backtests:TimeoutSeconds"] = "300",
            ["Studio:Editor:DotnetPath"] = dotnet,
            // roots.Lean is the shared checkout for real-engine runs, so the build root comes
            // from roots.Results (always in scratch), never from ScratchParent(roots).
            ["Studio:Editor:BuildRoot"] = Path.Combine(
                Directory.GetParent(Path.TrimEndingDirectorySeparator(roots.Results))!.FullName, "build"),
            ["Studio:Editor:TimeoutSeconds"] = "300",
            ["Studio:Port"] = port.ToString(),
            ["Studio:AllowedOrigins:0"] = $"http://127.0.0.1:{port}"
        };
    }

    private static void CopyFixtureDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var directory in Directory.GetDirectories(source))
        {
            CopyFixtureDirectory(directory, Path.Combine(target, Path.GetFileName(directory)));
        }
    }

    /// <summary>Publishes the staged result tree into a held run folder and releases the gate.</summary>
    private static void StageRichResult(string runDirectory, string tradesJson = null, bool includeChartArtifact = true)
    {
        var storage = Path.Combine(runDirectory, "storage", "wl-scorecard");
        var charts = Path.Combine(runDirectory, "storage", "wl-studio-chart");
        Directory.CreateDirectory(storage);
        Directory.CreateDirectory(charts);
        File.WriteAllText(Path.Combine(runDirectory, "result.json"), StagedResultJson);
        File.WriteAllText(Path.Combine(runDirectory, "result-summary.json"), StagedResultJson);
        File.WriteAllText(Path.Combine(storage, "equity-drawdown.json"), StagedCurveJson);
        File.WriteAllText(Path.Combine(storage, "closed-trades.json"), tradesJson ?? StagedTradesJson);
        File.WriteAllText(Path.Combine(storage, "nsf-positions.json"), "[]");
        if (includeChartArtifact)
        {
            File.WriteAllText(Path.Combine(charts, "SPY_R735QTJ8XC9X.json"), StagedChartJson);
        }
    }

    private static async Task RunStagerAsync(string resultsRoot, CancellationToken cancellation,
        string tradesJson = null, bool includeChartArtifact = true)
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
                    StageRichResult(directory, tradesJson, includeChartArtifact);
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
            string devToolsPort, bool stageRuns, string stagedTradesJson, bool includeChartArtifact)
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
                ? Task.Run(() => RunStagerAsync(roots.Results, _stagerCts.Token, stagedTradesJson, includeChartArtifact))
                : Task.CompletedTask;
        }

        public string BaseUrl { get; }
        public string DevToolsPort { get; }

        /// <summary>Stops the run stager so later runs stay active (held at the gate) instead of
        /// completing — for scenarios that need a run active while another is picked.</summary>
        public void StopStager()
        {
            _stagerCts.Cancel();
        }

        public static async Task<PageSession> StartAsync(BacktestRoots roots, string chromium,
            string launcher, bool stageRuns, bool realEngine = false, string stagedTradesJson = null,
            bool includeChartArtifact = true)
        {
            var port = FreePort();
            var overrides = realEngine
                ? RealPageOverrides(roots, port)
                : PageOverrides(roots, port, launcher);
            var app = J2Round2TestHost.CreateApp(roots, overrides);
            await app.StartAsync();
            // roots.Lean may be the shared checkout for real-engine runs, so derive the
            // profile from roots.Results (always in scratch) and the unique port: a stale
            // DevToolsActivePort from an earlier session can then never be picked up.
            var profile = Path.Combine(
                Directory.GetParent(Path.TrimEndingDirectorySeparator(roots.Results))!.FullName,
                "chromium-profile-" + port);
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
                devToolsPort, stageRuns, stagedTradesJson, includeChartArtifact);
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
    public async Task SettingsDraftSurvivesSwitchingAndSavePersistsIt()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-settings-draft");
        File.WriteAllText(Path.Combine(roots.Strategy, "Alpha.cs"), AlphaSource);
        File.WriteAllText(Path.Combine(roots.Strategy, "Beta.cs"), BetaSource);
        WriteSettings(roots, "Alpha.cs", "0123456789abcdef0123456789abcdef", "{\"startingCapital\": 11111}");
        WriteSettings(roots, "Beta.cs", "fedcba9876543210fedcba9876543210", "{\"startingCapital\": 54321}");
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: false);
        await session.RunDriverAsync("settings-draft", 180);
    }

    [Test]
    public async Task LoadingDisablesTheFormSaveAndRun()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-loading");
        File.WriteAllText(Path.Combine(roots.Strategy, "Alpha.cs"), AlphaSource);
        File.WriteAllText(Path.Combine(roots.Strategy, "Beta.cs"), BetaSource);
        WriteSettings(roots, "Alpha.cs", "0123456789abcdef0123456789abcdef", "{\"startingCapital\": 11111}");
        WriteSettings(roots, "Beta.cs", "fedcba9876543210fedcba9876543210", "{\"startingCapital\": 54321}");
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: false);
        await session.RunDriverAsync("loading-disables", 180);
    }

    [Test]
    public async Task LateFileAndParametersAnswersNeverPaint()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-late2");
        File.WriteAllText(Path.Combine(roots.Strategy, "Alpha.cs"), AlphaSource);
        File.WriteAllText(Path.Combine(roots.Strategy, "Beta.cs"), BetaSource);
        WriteSettings(roots, "Alpha.cs", "0123456789abcdef0123456789abcdef", "{\"startingCapital\": 11111}");
        WriteSettings(roots, "Beta.cs", "fedcba9876543210fedcba9876543210", "{\"startingCapital\": 54321}");
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: false);
        await session.RunDriverAsync("late-answers-2", 180);
    }

    [Test]
    public async Task RenameMovesDraftsAndDeleteDropsThem()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-rename-drafts");
        File.WriteAllText(Path.Combine(roots.Strategy, "Alpha.cs"), AlphaSource);
        WriteSettings(roots, "Alpha.cs", "0123456789abcdef0123456789abcdef", "{\"startingCapital\": 11111}");
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: false);
        await session.RunDriverAsync("rename-delete-drafts", 240);
    }

    [Test]
    public async Task ActiveRunIsTrackedAcrossSwitchesAndReload()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-run-tracking");
        File.WriteAllText(Path.Combine(roots.Strategy, "PageStrategy.cs"), StrategyTemplate.Create("PageStrategy"));
        File.WriteAllText(Path.Combine(roots.Strategy, "Beta.cs"), BetaSource);
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: true);
        await session.RunDriverAsync("run-tracking", 600);
    }

    [Test]
    public async Task PeriodReturnsStayWithTheSelectedRunAndScrollInsideEachTable()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-periods");
        File.WriteAllText(Path.Combine(roots.Strategy, "PageStrategy.cs"), StrategyTemplate.Create("PageStrategy"));
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: true);
        await session.RunDriverAsync("period-runs", 420);
        var runs = Directory.GetDirectories(roots.Results);
        Assert.AreEqual(2, runs.Length);
        foreach (var run in runs)
        {
            var artifact = JsonNode.Parse(ResultsImportTests.PeriodJson(Path.GetFileName(run)));
            artifact["AlgorithmId"] = StrategyTemplate.Namespace + ".PageStrategy";
            var months = artifact["Monthly"]["Rows"].AsArray();
            var year = artifact["Annual"]["Rows"][0];
            if (run == runs[0])
            {
                months[0]["Return"] = 0.25m;
                months[0]["CloseEquity"] = 125;
                months[1]["PreviousCloseEquity"] = 125;
                year["Return"] = 0.25m;
                year["CloseEquity"] = 125;
            }
            else
            {
                artifact["TzdbVersion"] = "2025b";
                artifact["ConfiguredEndLocal"] = "2024-04-30T23:59:59.9999999";
                artifact["ObservedEndTimeUtc"] = "2024-04-30T20:00:00Z";
                year["CloseTimeUtc"] = "2024-04-30T20:00:00Z";
                artifact["Diagnostics"]["EligiblePointCount"] = 3;
                year["CloseEquity"] = 90;
                year["Return"] = -0.1m;
                months.Add(JsonNode.Parse("""
                    {"PeriodStart":"2024-03-01","PeriodEnd":"2024-03-31","Return":null,"Reason":"missing-previous-close",
                     "PreviousCloseTimeUtc":null,"PreviousCloseEquity":null,"CloseTimeUtc":"2024-03-29T20:00:00Z",
                     "CloseEquity":100,"IsPartial":false,"Warnings":["reconciliation-exception"]}
                    """));
                months.Add(JsonNode.Parse("""
                    {"PeriodStart":"2024-04-01","PeriodEnd":"2024-04-30","Return":-0.1,"Reason":null,
                     "PreviousCloseTimeUtc":"2024-03-29T20:00:00Z","PreviousCloseEquity":100,
                     "CloseTimeUtc":"2024-04-30T20:00:00Z","CloseEquity":90,"IsPartial":false,"Warnings":[]}
                    """));
            }
            File.WriteAllText(Path.Combine(run, "storage", "wl-scorecard", "period-returns.json"), artifact.ToJsonString());
        }
        TestContext.WriteLine(await session.RunDriverAsync("period-returns", 120, runs.Select(Path.GetFileName).ToArray()));
    }

    [Test]
    public async Task ChoosingARunClearsNumbersAndAFailedLoadKeepsTheReason()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-run-switch");
        File.WriteAllText(Path.Combine(roots.Strategy, "PageStrategy.cs"), StrategyTemplate.Create("PageStrategy"));
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: true);
        await session.RunDriverAsync("run-switch-clears", 420);
    }

    [Test]
    public async Task LeavingWithUnsavedEditsTriggersTheBrowserWarning()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-beforeunload");
        File.WriteAllText(Path.Combine(roots.Strategy, "Alpha.cs"), AlphaSource);
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: false);
        await session.RunDriverAsync("beforeunload", 180);
    }

    [Test]
    public async Task CorruptSettingsStillOpensCodeAndRuns()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-corrupt");
        File.WriteAllText(Path.Combine(roots.Strategy, "PageStrategy.cs"), StrategyTemplate.Create("PageStrategy"));
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: true);
        await session.RunDriverAsync("corrupt-settings", 420, "before");
        var settingsFile = Path.Combine(roots.Strategy, ".studio", "strategies", "PageStrategy.cs.json");
        Assert.IsTrue(File.Exists(settingsFile), "the run created the settings file");
        File.WriteAllText(settingsFile, "{ this is not json");
        await session.RunDriverAsync("corrupt-settings", 180, "after");
    }

    [Test]
    public async Task UnsupportedSettingsAreDisabledWithTheReasonAndNotSent()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-capabilities");
        File.WriteAllText(Path.Combine(roots.Strategy, "PageStrategy.cs"), StrategyTemplate.Create("PageStrategy"));
        File.WriteAllText(Path.Combine(roots.Strategy, "Plain.cs"), PlainStrategySource);
        WriteSettings(roots, "Plain.cs", "0123456789abcdef0123456789abcdef",
            "{\"symbols\": [\"SPY\"], \"startingCapital\": 7777}");
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: true);
        await session.RunDriverAsync("capabilities", 420);
    }

    [Test]
    public async Task ChartTabNamesTheSymbolsLeftOutOfCapture()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-capture-left-out");
        File.WriteAllText(Path.Combine(roots.Strategy, "PageStrategy.cs"), StrategyTemplate.Create("PageStrategy"));
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: true);
        await session.RunDriverAsync("capture-left-out", 420);
    }

    [Test]
    public async Task BySymbolRowFiltersPositionsToExactlyThatSymbol()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-bysymbol-exact");
        File.WriteAllText(Path.Combine(roots.Strategy, "PageStrategy.cs"), StrategyTemplate.Create("PageStrategy"));
        // The fixture trades SPY and SPYG, so the exact row filter and a substring filter are told
        // apart, and the chart's trade count is checked against all trades while Positions is
        // filtered.
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py",
            stageRuns: true, stagedTradesJson: StagedTradesWithSpygJson);
        await session.RunDriverAsync("bysymbol-exact", 420);
    }

    [TestCase("editor-identity")]
    [TestCase("builtin-boot")]
    [TestCase("empty-boot")]
    [TestCase("delete-failure")]
    [TestCase("reopen-save")]
    [TestCase("boot-race")]
    [TestCase("result-identity")]
    public async Task WorkspaceTransitions(string scenario)
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-" + scenario);
        File.WriteAllText(Path.Combine(roots.Strategy, "Alpha.cs"), AlphaSource);
        File.WriteAllText(Path.Combine(roots.Strategy, "Beta.cs"), BetaSource);
        File.WriteAllText(Path.Combine(roots.Strategy, "PageStrategy.cs"), StrategyTemplate.Create("PageStrategy"));
        WriteSettings(roots, "Alpha.cs", "0123456789abcdef0123456789abcdef", "{\"startingCapital\": 11111}");
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py",
            stageRuns: scenario == "result-identity");
        await session.RunDriverAsync(scenario, 300);
    }

    [TestCase("renamed")]
    [TestCase("reused")]
    public async Task RunCompletionFollowsStrategyIdentity(string destination)
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-run-" + destination);
        File.WriteAllText(Path.Combine(roots.Strategy, "PageStrategy.cs"), StrategyTemplate.Create("PageStrategy"));
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: false);
        // Keep the page and its poll alive across both driver invocations. The launcher cannot
        // finish until the rename (and, for the second case, creation at the old path) is done.
        await session.RunDriverAsync("rename-active", 300, destination);
        var run = Directory.GetDirectories(roots.Results).Single();
        await BacktestTestSupport.WaitForFile(Path.Combine(run, "ready"), 15);
        StageRichResult(run);
        File.WriteAllText(Path.Combine(run, "parent-first"), "1");
        File.WriteAllText(Path.Combine(run, "release"), "1");
        await session.RunDriverAsync("after-rename", 120, destination);
    }

    [Test]
    public async Task RunClickedBeforeASwitchIsSavedStartedAndTrackedForTheCapturedPath()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-held-run");
        File.WriteAllText(Path.Combine(roots.Strategy, "PageStrategy.cs"), StrategyTemplate.Create("PageStrategy"));
        File.WriteAllText(Path.Combine(roots.Strategy, "Beta.cs"), BetaSource);
        WriteSettings(roots, "Beta.cs", "fedcba9876543210fedcba9876543210", "{\"startingCapital\": 54321}");
        // No stager: the started run stays active at the gate until the scenario cancels it.
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: false);
        await session.RunDriverAsync("held-run-switch", 420);
    }

    [Test]
    public async Task TextTypedDuringASaveStaysMarkedUnsavedAgainstTheSentBaseline()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-typed-meanwhile");
        File.WriteAllText(Path.Combine(roots.Strategy, "Alpha.cs"), AlphaSource);
        File.WriteAllText(Path.Combine(roots.Strategy, "Beta.cs"), BetaSource);
        WriteSettings(roots, "Alpha.cs", "0123456789abcdef0123456789abcdef", "{\"startingCapital\": 11111}");
        WriteSettings(roots, "Beta.cs", "fedcba9876543210fedcba9876543210", "{\"startingCapital\": 54321}");
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: false);
        await session.RunDriverAsync("save-typed-meanwhile", 240);
    }

    [Test]
    public async Task RenameConfirmedAfterASwitchStillMovesTheModelAndDrafts()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-held-rename");
        File.WriteAllText(Path.Combine(roots.Strategy, "Alpha.cs"), AlphaSource);
        File.WriteAllText(Path.Combine(roots.Strategy, "Beta.cs"), BetaSource);
        WriteSettings(roots, "Alpha.cs", "0123456789abcdef0123456789abcdef", "{\"startingCapital\": 11111}");
        WriteSettings(roots, "Beta.cs", "fedcba9876543210fedcba9876543210", "{\"startingCapital\": 54321}");
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: false);
        await session.RunDriverAsync("held-rename-switch", 240);
    }

    [Test]
    public async Task DeleteConfirmedAfterASwitchDropsThePathAndKeepsSharedEdits()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-held-delete");
        File.WriteAllText(Path.Combine(roots.Strategy, "Alpha.cs"), AlphaSource);
        File.WriteAllText(Path.Combine(roots.Strategy, "Beta.cs"), BetaSource);
        Directory.CreateDirectory(Path.Combine(roots.Strategy, "shared"));
        File.WriteAllText(Path.Combine(roots.Strategy, "shared", "Helper.cs"),
            "namespace WorkspaceStrategies\n{\n    public static class Helper\n    {\n        public static int Value() => 1;\n    }\n}\n");
        WriteSettings(roots, "Alpha.cs", "0123456789abcdef0123456789abcdef", "{\"startingCapital\": 11111}");
        WriteSettings(roots, "Beta.cs", "fedcba9876543210fedcba9876543210", "{\"startingCapital\": 54321}");
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: false);
        await session.RunDriverAsync("held-delete-switch", 240);
    }

    [Test]
    public async Task Poll404EndsTheActiveRunAndRepeatedFailuresKeepRetrying()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-poll-failures");
        File.WriteAllText(Path.Combine(roots.Strategy, "PageStrategy.cs"), StrategyTemplate.Create("PageStrategy"));
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: false);
        await session.RunDriverAsync("poll-failures", 420);
    }

    [Test]
    public async Task PickingARunWhileAnotherIsActiveKeepsBothHonest()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-pick-while-active");
        File.WriteAllText(Path.Combine(roots.Strategy, "PageStrategy.cs"), StrategyTemplate.Create("PageStrategy"));
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: true);
        await session.RunDriverAsync("pick-run-while-active", 420, "first");
        // The second run must stay active while the completed one is picked: stop the stager.
        session.StopStager();
        await session.RunDriverAsync("pick-run-while-active", 300, "second");
        var activeRun = Directory.GetDirectories(roots.Results)
            .Single(directory => !File.Exists(Path.Combine(directory, "release")));
        StageRichResult(activeRun);
        File.WriteAllText(Path.Combine(activeRun, "parent-first"), "1");
        File.WriteAllText(Path.Combine(activeRun, "release"), "1");
        await session.RunDriverAsync("pick-run-while-active", 120, "after-completion");
    }

    [TestCase("-0.00003", "-0.00003")]
    [TestCase("-0.01", "-0.01")]
    [TestCase("-0.03", "-0.03")]
    public async Task DistributionAxisLabelsDoNotOverlapOrHideSmallLosses(string minimum, string expectedLabel)
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-distribution-axis");
        File.WriteAllText(Path.Combine(roots.Strategy, "PageStrategy.cs"), StrategyTemplate.Create("PageStrategy"));
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py",
            stageRuns: true, stagedTradesJson: TinyDistributionTrades(minimum));
        await session.RunDriverAsync("distribution-axis", 180, minimum, expectedLabel);
    }

    [Test]
    public async Task NothingCapturedSaysWhyOnTheChartTab()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-nothing-captured");
        File.WriteAllText(Path.Combine(roots.Strategy, "Plain.cs"), PlainStrategySource);
        // The run completes with a result but no chart artifact, so the chart tab must show the
        // page's own nothing-captured message with the reason.
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py",
            stageRuns: true, includeChartArtifact: false);
        await session.RunDriverAsync("nothing-captured", 420);
    }

    [Test]
    public async Task CompileErrorBehindAWarningInASecondFileOpensThatFileAtTheError()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-error-second-file");
        File.WriteAllText(Path.Combine(roots.Strategy, "PageStrategy.cs"), StrategyTemplate.Create("PageStrategy"));
        Directory.CreateDirectory(Path.Combine(roots.Strategy, "shared"));
        File.WriteAllText(Path.Combine(roots.Strategy, "shared", "Helper.cs"),
            "namespace WorkspaceStrategies\n{\n    public static class Helper\n    {\n        public static int Value() => 1;\n    }\n}\n");
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: false);
        await session.RunDriverAsync("compile-error-second-file", 300);
    }

    [Test]
    public async Task WorkspacePositionsKeepTheFullSymbolIdInTheTooltip()
    {
        // PR4 port of the old Results page check: that page is removed; the workspace Positions
        // list keeps the full symbol id in each row's tooltip while the cell shows the ticker.
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-workspace-symbols");
        File.WriteAllText(Path.Combine(roots.Strategy, "PageStrategy.cs"), StrategyTemplate.Create("PageStrategy"));
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: true);
        await session.RunDriverAsync("workspace-symbols", 420);
    }

    [Test]
    public async Task ChartTabLifecycleTearsDownAndRebuildsOnTheWorkspacePage()
    {
        // PR4 port of the removed shell's chart-tab VM lifecycle tests, proven on the real
        // workspace page. No stager: the fixture stages each run between driver phases, so the
        // two runs carry different trade counts and a chart rebuild is observable.
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-chart-lifecycle");
        File.WriteAllText(Path.Combine(roots.Strategy, "PageStrategy.cs"), StrategyTemplate.Create("PageStrategy"));
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: false);
        await session.RunDriverAsync("chart-lifecycle", 420, "first");
        var firstRun = Directory.GetDirectories(roots.Results).Single();
        await BacktestTestSupport.WaitForFile(Path.Combine(firstRun, "ready"), 15);
        StageRichResult(firstRun);
        File.WriteAllText(Path.Combine(firstRun, "parent-first"), "1");
        File.WriteAllText(Path.Combine(firstRun, "release"), "1");
        await session.RunDriverAsync("chart-lifecycle", 420, "second");
        var secondRun = Directory.GetDirectories(roots.Results).Single(directory => directory != firstRun);
        await BacktestTestSupport.WaitForFile(Path.Combine(secondRun, "ready"), 15);
        StageRichResult(secondRun, TinyDistributionTrades("0.5"));
        File.WriteAllText(Path.Combine(secondRun, "parent-first"), "1");
        File.WriteAllText(Path.Combine(secondRun, "release"), "1");
        await session.RunDriverAsync("chart-lifecycle", 420, "third");
    }

    [Test]
    public async Task ChartTabPendingMountsCannotPileUpAcrossRapidVisits()
    {
        // Ports the removed app-shell pending-mount and quiet-period cases to the real Workspace
        // controller. One held chart-list response is shared by four rapid Chart visits.
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-chart-pending");
        File.WriteAllText(Path.Combine(roots.Strategy, "PageStrategy.cs"), StrategyTemplate.Create("PageStrategy"));
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: true);
        await session.RunDriverAsync("chart-pending", 420);
    }

    [Test]
    public async Task LayoutFitsTheWindowAtBothWidthsOnEveryTab()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-layout");
        File.WriteAllText(Path.Combine(roots.Strategy, "PageStrategy.cs"), StrategyTemplate.Create("PageStrategy"));
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: true);
        await session.RunDriverAsync("layout", 420);
    }

    [Test]
    public async Task NavigationSurfacesRenderAtDesktopAndPhoneWidths()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var roots = BacktestTestSupport.NewScratch("ws-page-navigation-surfaces");
        var optimizerRun = Path.Combine(roots.Results, ResultsTestSupport.Optimizer);
        CopyFixtureDirectory(Path.Combine(ResultsTestSupport.FixturesDirectory, "p4-scorecard"), optimizerRun);
        CopyFixtureDirectory(Path.Combine(ResultsTestSupport.TestsDirectory, "TestData", "optimizer-run"), optimizerRun);
        var shotsDir = Environment.GetEnvironmentVariable("STUDIO_NAV_SHOTS_DIR") ?? string.Empty;
        await using var session = await PageSession.StartAsync(roots, chromium, "fixtures/gate-launcher.py", stageRuns: false);
        await session.RunDriverAsync("navigation-surfaces", 180, shotsDir);
        if (shotsDir != string.Empty)
        {
            Assert.AreEqual(6, Directory.GetFiles(shotsDir, "*.png").Length,
                "Workspace, Optimizer and History at desktop and phone widths");
        }
    }

    [Test]
    public async Task RealEngineFinalFlowSurvivesRestart()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var checkout = BacktestTestSupport.RepoRoot;
        var launcher = Path.Combine(checkout, "Launcher", "bin", "Release", "QuantConnect.Lean.Launcher.dll");
        var spyData = Path.Combine(checkout, "Data", "equity", "usa", "minute", "spy", "20131007_trade.zip");
        if (!File.Exists(launcher) || !File.Exists(spyData) || !File.Exists(RealDotnet()))
        {
            Assert.Inconclusive("Release solution or SPY sample data not present");
        }
        var scratch = BacktestTestSupport.NewScratch("ws-page-final-flow");
        var roots = scratch with { Lean = checkout, Data = Path.Combine(checkout, "Data") };
        await using var session = await PageSession.StartAsync(roots, chromium, string.Empty,
            stageRuns: false, realEngine: true);
        var before = await session.RunDriverAsync("final-flow", 900, "before");
        StringAssert.Contains("final-flow before restart complete", before);
        await session.RestartAppAsync();
        var after = await session.RunDriverAsync("final-flow", 300, "after");
        StringAssert.Contains("final-flow after restart verified", after);
    }

    [Test]
    public async Task RealRunMatchesTheResultApiAndSavesScreenshotsOnlyWhenRequested()
    {
        var chromium = Chromium();
        if (!await J2Round2TestHost.ChromiumAvailable(chromium)) Assert.Inconclusive("Chromium cannot run here.");
        var checkout = BacktestTestSupport.RepoRoot;
        var launcher = Path.Combine(checkout, "Launcher", "bin", "Release", "QuantConnect.Lean.Launcher.dll");
        var spyData = Path.Combine(checkout, "Data", "equity", "usa", "minute", "spy", "20131007_trade.zip");
        if (!File.Exists(launcher) || !File.Exists(spyData) || !File.Exists(RealDotnet()))
        {
            Assert.Inconclusive("Release solution or SPY sample data not present");
        }
        var scratch = BacktestTestSupport.NewScratch("ws-page-real-run");
        var roots = scratch with { Lean = checkout, Data = Path.Combine(checkout, "Data") };
        var shotsDir = Environment.GetEnvironmentVariable("STUDIO_SHOTS_DIR") ?? string.Empty;
        await using var session = await PageSession.StartAsync(roots, chromium, string.Empty,
            stageRuns: false, realEngine: true);
        var output = await session.RunDriverAsync("real-run", 900, shotsDir);
        StringAssert.Contains("real-run Sharpe checked against Lean statistics (ScoreCard value absent)", output);
        if (shotsDir == string.Empty)
        {
            // Without STUDIO_SHOTS_DIR the driver captures nothing; nothing may appear on disk.
            // Scan the scratch tree only: roots.Lean is the shared checkout here, so
            // ScratchParent(roots) would walk every worktree under the git parent.
            var scratchRoot = Directory.GetParent(Path.TrimEndingDirectorySeparator(roots.Results))!.FullName;
            Assert.IsEmpty(Directory.GetFiles(scratchRoot, "*.png", SearchOption.AllDirectories),
                "without STUDIO_SHOTS_DIR the screenshot test must save nothing");
        }
        else
        {
            // 4 tabs + 6 result sub-tabs at two widths, the phone tree drawer, a selected trade.
            Assert.AreEqual(20, Directory.GetFiles(shotsDir, "*.png").Length,
                "every tab and sub-tab at 1600px and 400px, plus the drawer and a selected trade");
        }
    }
}
