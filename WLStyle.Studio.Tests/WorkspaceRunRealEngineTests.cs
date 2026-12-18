using System.Net;
using System.Text.Json;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// One real-engine test: a workspace SMA strategy on the local SPY sample data completes with
/// trades, then a changed parameter default in the source changes the result. Needs the Release
/// solution built and the repo Data tree; otherwise inconclusive.
/// </summary>
[TestFixture]
[Category("RealBacktest")]
public class WorkspaceRunRealEngineTests
{
    private static string RealDotnet()
    {
        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet");
        return Path.Combine(dotnetRoot, "dotnet");
    }

    private static string SmaSource(int fastDefault) =>
        "using System.Collections.Generic;\n" +
        "using QuantConnect;\n" +
        "using QuantConnect.Algorithm.WLStyle;\n" +
        "using QuantConnect.Data;\n" +
        "using QuantConnect.Orders;\n" +
        "\n" +
        "namespace WorkspaceStrategies\n" +
        "{\n" +
        "    public sealed class SmaWorkspaceStrategy : WLStrategyBase\n" +
        "    {\n" +
        "        private readonly Dictionary<Symbol, TimeSeries> _fast = new();\n" +
        "        private readonly Dictionary<Symbol, TimeSeries> _slow = new();\n" +
        "\n" +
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
        "            var fastPeriod = AddParameter(\"Fast\", " + fastDefault + ", 5, 15, 1);\n" +
        "            var slowPeriod = AddParameter(\"Slow\", 30, 20, 50, 1);\n" +
        "            _fast.Add(bars.Symbol, WLSeries.SMA(bars.Close, fastPeriod));\n" +
        "            _slow.Add(bars.Symbol, WLSeries.SMA(bars.Close, slowPeriod));\n" +
        "        }\n" +
        "\n" +
        "        protected override void Execute(BarHistory bars, int idx)\n" +
        "        {\n" +
        "            if (idx == 0)\n" +
        "            {\n" +
        "                return;\n" +
        "            }\n" +
        "            if (_fast[bars.Symbol].CrossesOver(_slow[bars.Symbol], idx)\n" +
        "                && !HasOpenPosition(bars, PositionType.Long))\n" +
        "            {\n" +
        "                PlaceTrade(bars, TransactionType.Buy, OrderType.Market, 1m, signalName: \"SMA crossover\");\n" +
        "            }\n" +
        "            else if (_fast[bars.Symbol].CrossesUnder(_slow[bars.Symbol], idx)\n" +
        "                && HasOpenPosition(bars, PositionType.Long))\n" +
        "            {\n" +
        "                ClosePosition(bars, \"SMA crossunder\");\n" +
        "            }\n" +
        "        }\n" +
        "    }\n" +
        "}\n";

    private const string TypeName = "WorkspaceStrategies.SmaWorkspaceStrategy";

    private static string ResultPath(string results, string id) =>
        Path.Combine(results, id, TypeName + ".json");

    private static int TradeCount(string results, string id)
    {
        Assert.IsTrue(File.Exists(ResultPath(results, id)), "result document missing for " + id);
        using var document = JsonDocument.Parse(File.ReadAllText(ResultPath(results, id)));
        return document.RootElement.GetProperty("totalPerformance").GetProperty("closedTrades").GetArrayLength();
    }

    private static string ClosedTradesText(string results, string id)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(ResultPath(results, id)));
        return document.RootElement.GetProperty("totalPerformance").GetProperty("closedTrades").GetRawText();
    }

    /// <summary>Closed trades with per-run order ids removed, so two runs with the same
    /// effective parameters compare equal.</summary>
    private static string ClosedTradesWithoutIds(string results, string id)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(ClosedTradesText(results, id))!.AsArray();
        foreach (var trade in node)
        {
            trade!.AsObject().Remove("id");
        }
        return node.ToJsonString();
    }

    [Test]
    public async Task WorkspaceSmaStrategyCompletesWithTradesAndAChangedDefaultChangesTheResult()
    {
        var checkout = BacktestTestSupport.RepoRoot;
        var release = Path.Combine(checkout, "Launcher", "bin", "Release");
        var launcher = Path.Combine(release, "QuantConnect.Lean.Launcher.dll");
        var engine = Path.Combine(release, "QuantConnect.Algorithm.WLStyle.dll");
        var spyData = Path.Combine(checkout, "Data", "equity", "usa", "minute", "spy", "20131007_trade.zip");
        if (!File.Exists(launcher) || !File.Exists(engine) || !File.Exists(spyData) || !File.Exists(RealDotnet()))
        {
            Assert.Inconclusive("Release solution or SPY sample data not present");
        }
        Assert.IsTrue(StudioCapabilityReader.HasEngineContract(engine),
            "The built WLStyle engine assembly must declare the P5-G adapter contract.");

        var scratch = BacktestTestSupport.NewScratch("ws-real-engine");
        var roots = scratch with { Lean = checkout, Data = Path.Combine(checkout, "Data") };
        var sourcePath = Path.Combine(roots.Strategy, "SmaWorkspace.cs");
        File.WriteAllText(sourcePath, SmaSource(10));

        var dotnet = RealDotnet();
        var overrides = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Studio:Backtests:LauncherKind"] = "dotnet",
            ["Studio:Backtests:LauncherConfig"] = "Launcher/config.json",
            ["Studio:Backtests:LauncherAssembly"] = "Launcher/bin/Release/QuantConnect.Lean.Launcher.dll",
            ["Studio:Backtests:AlgorithmAssembly"] = "Launcher/bin/Release/QuantConnect.Algorithm.CSharp.dll",
            ["Studio:Backtests:WorkingDirectory"] = "Launcher/bin/Release",
            ["Studio:Backtests:DotnetPath"] = dotnet,
            ["Studio:Backtests:TimeoutSeconds"] = "180",
            ["Studio:Editor:DotnetPath"] = dotnet,
            ["Studio:Editor:BuildRoot"] = Path.Combine(WorkspaceRunApiTests.ScratchParent(scratch), "build"),
            ["Studio:Editor:TimeoutSeconds"] = "300"
        };
        await using var host = await BacktestHostFixture.StartAsync(roots, overrides);

        // First run: the workspace SMA strategy as saved.
        var firstHash = await WorkspaceRunApiTests.SourceHashOf(host, "SmaWorkspace.cs");
        var first = await WorkspaceRunApiTests.PostRun(host, "SmaWorkspace.cs", firstHash);
        Assert.AreEqual(HttpStatusCode.Accepted, first.StatusCode, await first.Content.ReadAsStringAsync());
        using var firstDocument = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var firstId = firstDocument.RootElement.GetProperty("id").GetString()!;
        var firstManifest = await BacktestTestSupport.WaitForTerminal(host, firstId, 240);
        Assert.AreEqual(RunStatus.Completed, firstManifest.Status,
            "first workspace run failed: " + firstManifest.FailureCode + " " + firstManifest.FailureReason);
        var firstTrades = TradeCount(roots.Results, firstId);
        Assert.Greater(firstTrades, 0, "the workspace SMA strategy completes with trades");
        var firstClosedTrades = ClosedTradesText(roots.Results, firstId);

        // A changed parameter default in the source changes the result.
        File.WriteAllText(sourcePath, SmaSource(6));
        var secondHash = await WorkspaceRunApiTests.SourceHashOf(host, "SmaWorkspace.cs");
        Assert.AreNotEqual(firstHash, secondHash);
        var second = await WorkspaceRunApiTests.PostRun(host, "SmaWorkspace.cs", secondHash);
        Assert.AreEqual(HttpStatusCode.Accepted, second.StatusCode, await second.Content.ReadAsStringAsync());
        using var secondDocument = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        var secondId = secondDocument.RootElement.GetProperty("id").GetString()!;
        Assert.AreNotEqual(firstId, secondId);
        var secondManifest = await BacktestTestSupport.WaitForTerminal(host, secondId, 240);
        Assert.AreEqual(RunStatus.Completed, secondManifest.Status,
            "second workspace run failed: " + secondManifest.FailureCode + " " + secondManifest.FailureReason);
        var secondClosedTrades = ClosedTradesText(roots.Results, secondId);

        Assert.AreNotEqual(firstClosedTrades, secondClosedTrades,
            "a changed parameter default in the source changes the result");

        // Each run kept its own exact build and source.
        Assert.AreNotEqual(
            File.ReadAllBytes(Path.Combine(roots.Results, firstId, "build", "WLStyle.Workspace.Strategy.dll")),
            File.ReadAllBytes(Path.Combine(roots.Results, secondId, "build", "WLStyle.Workspace.Strategy.dll")),
            "the two runs launched different builds");

        // A supplied settings.parameters value reaches the engine: the second source defaults
        // Fast to 6, but an explicit Fast=10 override reproduces the first run's trades exactly.
        var third = await WorkspaceRunApiTests.PostRun(host, "SmaWorkspace.cs", secondHash,
            new BacktestSettings
            {
                Dataset = "local-lean",
                Parameters = new Dictionary<string, string> { ["Fast"] = "10" }
            });
        Assert.AreEqual(HttpStatusCode.Accepted, third.StatusCode, await third.Content.ReadAsStringAsync());
        using var thirdDocument = JsonDocument.Parse(await third.Content.ReadAsStringAsync());
        var thirdId = thirdDocument.RootElement.GetProperty("id").GetString()!;
        var thirdManifest = await BacktestTestSupport.WaitForTerminal(host, thirdId, 240);
        Assert.AreEqual(RunStatus.Completed, thirdManifest.Status,
            "third workspace run failed: " + thirdManifest.FailureCode + " " + thirdManifest.FailureReason);
        Assert.AreEqual("10", thirdManifest.Parameters["Fast"],
            "the supplied parameter value is recorded in the run manifest");
        Assert.AreEqual(ClosedTradesWithoutIds(roots.Results, firstId),
            ClosedTradesWithoutIds(roots.Results, thirdId),
            "a supplied parameter value reaches the engine and reproduces the Fast=10 result "
            + "(order ids are per-run GUIDs and are compared without)");
    }

    /// <summary>
    /// The new-strategy template, created through the API, compiles and runs on the local SPY
    /// sample data with trades.
    /// </summary>
    [Test]
    public async Task TemplateCreatedStrategyRunsOnLocalSpyData()
    {
        var checkout = BacktestTestSupport.RepoRoot;
        var release = Path.Combine(checkout, "Launcher", "bin", "Release");
        var launcher = Path.Combine(release, "QuantConnect.Lean.Launcher.dll");
        var engine = Path.Combine(release, "QuantConnect.Algorithm.WLStyle.dll");
        var spyData = Path.Combine(checkout, "Data", "equity", "usa", "minute", "spy", "20131007_trade.zip");
        if (!File.Exists(launcher) || !File.Exists(engine) || !File.Exists(spyData) || !File.Exists(RealDotnet()))
        {
            Assert.Inconclusive("Release solution or SPY sample data not present");
        }

        var scratch = BacktestTestSupport.NewScratch("ws-template-real");
        var roots = scratch with { Lean = checkout, Data = Path.Combine(checkout, "Data") };
        var dotnet = RealDotnet();
        var overrides = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Studio:Backtests:LauncherKind"] = "dotnet",
            ["Studio:Backtests:LauncherConfig"] = "Launcher/config.json",
            ["Studio:Backtests:LauncherAssembly"] = "Launcher/bin/Release/QuantConnect.Lean.Launcher.dll",
            ["Studio:Backtests:AlgorithmAssembly"] = "Launcher/bin/Release/QuantConnect.Algorithm.CSharp.dll",
            ["Studio:Backtests:WorkingDirectory"] = "Launcher/bin/Release",
            ["Studio:Backtests:DotnetPath"] = dotnet,
            ["Studio:Backtests:TimeoutSeconds"] = "180",
            ["Studio:Editor:DotnetPath"] = dotnet,
            ["Studio:Editor:BuildRoot"] = Path.Combine(WorkspaceRunApiTests.ScratchParent(scratch), "build"),
            ["Studio:Editor:TimeoutSeconds"] = "300"
        };
        await using var host = await BacktestHostFixture.StartAsync(roots, overrides);

        var created = await host.PostAsync("/api/workspace/strategies/create", new { path = "TemplateSma.cs" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());

        // The template opts in to wl-symbols and the sizer pair, so the request carries them.
        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "TemplateSma.cs");
        var run = await WorkspaceRunApiTests.PostRun(host, "TemplateSma.cs", hash, new BacktestSettings
        {
            Dataset = "local-lean",
            Symbols = new[] { "SPY" },
            Sizer = "Quantity"
        });
        Assert.AreEqual(HttpStatusCode.Accepted, run.StatusCode, await run.Content.ReadAsStringAsync());
        using var runDocument = JsonDocument.Parse(await run.Content.ReadAsStringAsync());
        var runId = runDocument.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, runId, 240);
        Assert.AreEqual(RunStatus.Completed, manifest.Status,
            "template run failed: " + manifest.FailureCode + " " + manifest.FailureReason);

        var resultPath = Path.Combine(roots.Results, runId, "WorkspaceStrategies.TemplateSma.json");
        Assert.IsTrue(File.Exists(resultPath), "result document missing for " + runId);
        using var resultDocument = JsonDocument.Parse(File.ReadAllText(resultPath));
        var trades = resultDocument.RootElement.GetProperty("totalPerformance")
            .GetProperty("closedTrades").GetArrayLength();
        Assert.Greater(trades, 0, "the template strategy trades on the local SPY data");
    }

    [Test]
    public async Task DefaultChartCaptureDoesNotChangeTradingResults()
    {
        // Workspace runs capture chart data for their own symbols by default. Capture must not
        // change trading results: the same strategy runs once with capture explicitly disabled
        // and once with the server default (no captureCharts in the request), and the closed
        // trades of the two runs are identical.
        var checkout = BacktestTestSupport.RepoRoot;
        var release = Path.Combine(checkout, "Launcher", "bin", "Release");
        var launcher = Path.Combine(release, "QuantConnect.Lean.Launcher.dll");
        var engine = Path.Combine(release, "QuantConnect.Algorithm.WLStyle.dll");
        var spyData = Path.Combine(checkout, "Data", "equity", "usa", "minute", "spy", "20131007_trade.zip");
        if (!File.Exists(launcher) || !File.Exists(engine) || !File.Exists(spyData) || !File.Exists(RealDotnet()))
        {
            Assert.Inconclusive("Release solution or SPY sample data not present");
        }

        var scratch = BacktestTestSupport.NewScratch("ws-capture-real");
        var roots = scratch with { Lean = checkout, Data = Path.Combine(checkout, "Data") };
        var dotnet = RealDotnet();
        var overrides = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Studio:Backtests:LauncherKind"] = "dotnet",
            ["Studio:Backtests:LauncherConfig"] = "Launcher/config.json",
            ["Studio:Backtests:LauncherAssembly"] = "Launcher/bin/Release/QuantConnect.Lean.Launcher.dll",
            ["Studio:Backtests:AlgorithmAssembly"] = "Launcher/bin/Release/QuantConnect.Algorithm.CSharp.dll",
            ["Studio:Backtests:WorkingDirectory"] = "Launcher/bin/Release",
            ["Studio:Backtests:DotnetPath"] = dotnet,
            ["Studio:Backtests:TimeoutSeconds"] = "180",
            ["Studio:Editor:DotnetPath"] = dotnet,
            ["Studio:Editor:BuildRoot"] = Path.Combine(WorkspaceRunApiTests.ScratchParent(scratch), "build"),
            ["Studio:Editor:TimeoutSeconds"] = "300"
        };
        await using var host = await BacktestHostFixture.StartAsync(roots, overrides);

        var created = await host.PostAsync("/api/workspace/strategies/create", new { path = "CaptureSma.cs" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "CaptureSma.cs");

        // Run A: capture explicitly disabled.
        var off = await WorkspaceRunApiTests.PostRun(host, "CaptureSma.cs", hash, new BacktestSettings
        {
            Dataset = "local-lean",
            Symbols = new[] { "SPY" },
            Sizer = "Quantity",
            CaptureCharts = new ChartCaptureSettings { Enabled = false }
        });
        Assert.AreEqual(HttpStatusCode.Accepted, off.StatusCode, await off.Content.ReadAsStringAsync());
        using var offDocument = JsonDocument.Parse(await off.Content.ReadAsStringAsync());
        var offId = offDocument.RootElement.GetProperty("id").GetString()!;
        var offManifest = await BacktestTestSupport.WaitForTerminal(host, offId, 240);
        Assert.AreEqual(RunStatus.Completed, offManifest.Status,
            "capture-off run failed: " + offManifest.FailureCode + " " + offManifest.FailureReason);
        Assert.IsFalse(offManifest.Requested.ChartCapture!.Enabled, "capture was explicitly disabled");

        // Run B: no captureCharts in the request — the server defaults capture on for the run's
        // own symbols and records what it requested.
        var on = await WorkspaceRunApiTests.PostRun(host, "CaptureSma.cs", hash, new BacktestSettings
        {
            Dataset = "local-lean",
            Symbols = new[] { "SPY" },
            Sizer = "Quantity"
        });
        Assert.AreEqual(HttpStatusCode.Accepted, on.StatusCode, await on.Content.ReadAsStringAsync());
        using var onDocument = JsonDocument.Parse(await on.Content.ReadAsStringAsync());
        var onId = onDocument.RootElement.GetProperty("id").GetString()!;
        var onManifest = await BacktestTestSupport.WaitForTerminal(host, onId, 240);
        Assert.AreEqual(RunStatus.Completed, onManifest.Status,
            "capture-on run failed: " + onManifest.FailureCode + " " + onManifest.FailureReason);
        Assert.IsTrue(onManifest.Requested.ChartCapture!.Enabled,
            "the server defaulted capture on for the run's symbols");
        Assert.That(onManifest.Requested.ChartCapture.Symbols, Is.EqualTo(new[] { "SPY" }));

        // Capture actually happened: chart artifacts were written for the captured symbol.
        var chartDirectory = Path.Combine(roots.Results, onId, "storage", "wl-studio-chart");
        Assert.IsTrue(Directory.Exists(chartDirectory) && Directory.GetFiles(chartDirectory).Length > 0,
            "the defaulted capture wrote chart artifacts");

        // Trading results are identical: capture changed nothing but the artifacts. (The result
        // document is named after the strategy type, WorkspaceStrategies.CaptureSma.)
        string CapturedTrades(string id)
        {
            var path = Path.Combine(roots.Results, id, "WorkspaceStrategies.CaptureSma.json");
            Assert.IsTrue(File.Exists(path), "result document missing for " + id);
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var trades = document.RootElement.GetProperty("totalPerformance").GetProperty("closedTrades");
            Assert.Greater(trades.GetArrayLength(), 0, "the strategy trades on the local SPY data");
            var node = System.Text.Json.Nodes.JsonNode.Parse(trades.GetRawText())!.AsArray();
            foreach (var trade in node)
            {
                trade!.AsObject().Remove("id");
            }
            return node.ToJsonString();
        }

        Assert.AreEqual(CapturedTrades(offId), CapturedTrades(onId),
            "chart capture must not change trading results (order ids are per-run GUIDs and are compared without)");
    }
}
