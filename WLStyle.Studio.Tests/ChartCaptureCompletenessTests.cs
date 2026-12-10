using System.Net;
using System.Text.Json;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// A real engine run with every indicator family must hand Studio a complete artifact: no dropped
/// indicator values, no dropped bars, no dropped markers. The check reads the artifact the engine
/// wrote and the status the Charts API serves; when the run cannot be complete the failure message
/// prints the truncation records verbatim, so the reason is the engine's, not a guess.
/// </summary>
[TestFixture]
public sealed class ChartCaptureCompletenessTests
{
    private const string Strategy = "QuantConnect.Algorithm.CSharp.WLStyle.SmaCrossWLStyle";
    private static readonly string[] AllIndicators = { "SMA", "EMA", "BB", "RSI", "MACD", "ATR" };

    [Test]
    public async Task AllIndicatorsOverTheWholeRangeComeBackComplete()
    {
        var scratch = BacktestTestSupport.NewScratch("p6-chart-complete");
        var checkout = BacktestTestSupport.RepoRoot;
        var launcherPath = Path.Combine(checkout, "Launcher", "bin", "Release", "QuantConnect.Lean.Launcher.dll");
        var algorithmPath = Path.Combine(checkout, "Launcher", "bin", "Release", "QuantConnect.Algorithm.CSharp.dll");
        var enginePath = Path.Combine(checkout, "Launcher", "bin", "Release", "QuantConnect.Algorithm.WLStyle.dll");
        var dataPath = Path.Combine(checkout, "Data", "equity", "usa", "minute", "spy");
        if (!File.Exists(launcherPath) || !File.Exists(algorithmPath) || !File.Exists(enginePath)
            || !File.Exists(Path.Combine(dataPath, "20131007_trade.zip"))
            || !File.Exists(Path.Combine(dataPath, "20131011_trade.zip")))
        {
            Assert.Inconclusive("The built Lean launcher, strategy assembly, engine assembly, or SPY fixture data is missing.");
        }
        Assert.IsTrue(StudioCapabilityReader.HasEngineContract(enginePath),
            "The built WLStyle engine assembly must declare the P5-G adapter contract.");

        var roots = scratch with { Lean = checkout, Data = Path.Combine(checkout, "Data") };
        var launcher = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Studio:Backtests:LauncherKind"] = "dotnet",
            ["Studio:Backtests:LauncherConfig"] = "Launcher/config.json",
            ["Studio:Backtests:LauncherAssembly"] = "Launcher/bin/Release/QuantConnect.Lean.Launcher.dll",
            ["Studio:Backtests:AlgorithmAssembly"] = "Launcher/bin/Release/QuantConnect.Algorithm.CSharp.dll",
            ["Studio:Backtests:WorkingDirectory"] = "Launcher/bin/Release",
            ["Studio:Backtests:TimeoutSeconds"] = "300"
        };
        await using var host = await BacktestHostFixture.StartAsync(roots, launcher);
        var settings = BacktestTestSupport.Settings(Strategy);
        settings.StartDate = "2013-10-07";
        settings.EndDate = "2013-10-11";
        settings.CaptureCharts = new ChartCaptureSettings
        {
            Enabled = true, Symbols = new[] { "SPY" }, Indicators = AllIndicators
        };

        var response = await host.PostAsync("/api/backtests", settings);
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, body);
        using var started = JsonDocument.Parse(body);
        var id = started.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 300);
        Assert.AreEqual(RunStatus.Completed, manifest.Status, manifest.FailureCode);

        // The limits Studio asked for must be the ones the engine used: they sit in the run config.
        using (var config = JsonDocument.Parse(
                   await File.ReadAllTextAsync(Path.Combine(roots.Results, id, "config", "lean.json"))))
        {
            var parameters = config.RootElement.GetProperty("parameters");
            foreach (var (key, value) in ChartCaptureBudget.Parameters(1, AllIndicators))
            {
                Assert.AreEqual(value, parameters.GetProperty(key).GetString(), key + " reached the engine");
            }
        }

        var chartDir = Path.Combine(roots.Results, id, "storage", "wl-studio-chart");
        var artifacts = Directory.Exists(chartDir) ? Directory.GetFiles(chartDir, "*.json") : Array.Empty<string>();
        Assert.AreEqual(1, artifacts.Length, "one symbol was captured: " + chartDir);
        using var artifact = JsonDocument.Parse(await File.ReadAllTextAsync(artifacts[0]));
        var root = artifact.RootElement;
        var truncations = root.GetProperty("truncations");
        var why = truncations.GetArrayLength() == 0
            ? string.Empty
            : "truncations: " + truncations.GetRawText();
        Assert.AreEqual("complete", root.GetProperty("status").GetString(),
            "the whole bar range with all six families must be captured; " + why);

        var budget = root.GetProperty("budget");
        Assert.AreEqual(ChartCaptureBudget.MaxBars, budget.GetProperty("maxBars").GetInt32());
        Assert.AreEqual(ChartCaptureBudget.MaxMarkers, budget.GetProperty("maxMarkers").GetInt32());
        Assert.AreEqual(ChartCaptureBudget.MaxIndicatorValues(AllIndicators),
            budget.GetProperty("maxIndicators").GetInt32());
        Assert.AreEqual(ChartCaptureBudget.MaxPoints(AllIndicators), budget.GetProperty("maxPoints").GetInt32());

        var bars = root.GetProperty("bars").GetArrayLength();
        Assert.AreEqual(1950, bars, "a five-day SPY minute range is 1950 bars");
        var families = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var family in root.GetProperty("indicators").EnumerateArray())
        {
            families[family.GetProperty("name").GetString()!] = family.GetProperty("series").GetArrayLength();
        }
        CollectionAssert.AreEquivalent(new[] { "SMA", "EMA", "BB", "RSI", "MACD", "ATR" }, families.Keys,
            "every requested family is in the artifact");
        Assert.AreEqual(3, families["BB"]);
        Assert.AreEqual(3, families["MACD"]);
        var indicatorValues = 0;
        foreach (var family in root.GetProperty("indicators").EnumerateArray())
        {
            foreach (var series in family.GetProperty("series").EnumerateArray())
            {
                var count = series.GetProperty("values").GetArrayLength();
                Assert.Greater(count, 0, family.GetProperty("name").GetString() + " has values");
                indicatorValues += count;
            }
        }
        Assert.LessOrEqual(indicatorValues, ChartCaptureBudget.MaxIndicatorValues(AllIndicators),
            "indicator values stay inside the limit Studio asked for");
        Assert.Greater(indicatorValues, 4000,
            "more than the engine default of 4000 values, i.e. the limits Studio sends are in use");
        Assert.LessOrEqual(budget.GetProperty("usedBytes").GetInt64(), budget.GetProperty("maxBytes").GetInt64());

        // The Charts API is what the tab reads; it must report the same complete status.
        using var list = JsonDocument.Parse(await host.Client.GetStringAsync($"/api/results/{id}/charts"));
        Assert.AreEqual("available", list.RootElement.GetProperty("availability").GetString());
        var symbols = list.RootElement.GetProperty("symbols");
        Assert.AreEqual(1, symbols.GetArrayLength());
        Assert.AreEqual("complete", symbols[0].GetProperty("status").GetString());
        Assert.Greater(symbols[0].GetProperty("sizeBytes").GetInt64(), 1024 * 1024,
            "a five-day minute capture with all six families is a megabyte or more");
        TestContext.Out.WriteLine($"artifact: {bars} bars, {indicatorValues} indicator values, "
            + $"{root.GetProperty("markers").GetArrayLength()} markers, "
            + $"{budget.GetProperty("usedBytes").GetInt64()} bytes");
    }
}
