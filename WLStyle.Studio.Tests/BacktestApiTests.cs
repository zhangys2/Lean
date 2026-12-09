using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;

namespace QuantConnect.WLStyle.Studio.Tests;

[TestFixture]
public class BacktestApiTests
{
    [Test]
    public async Task StrategiesEndpointReturnsCatalogWithAvailability()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("api-catalog"));
        var strategies = await host.Client.GetFromJsonAsync<JsonElement>("/api/strategies");
        Assert.AreEqual(JsonValueKind.Array, strategies.ValueKind);
        Assert.IsTrue(strategies.EnumerateArray().Any(item =>
            item.GetProperty("typeName").GetString() == BacktestTestSupport.Strategy));
    }

    [Test]
    public async Task BacktestEndpointRejectsUnsupportedSettings()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("api-invalid"));
        var settings = BacktestTestSupport.Settings();
        settings.Dataset = "custom-cloud";
        settings.Symbols = new[] { "ZZZZ" };
        settings.Resolution = "Weekly";

        var response = await host.PostAsync("/api/backtests", settings);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var fields = document.RootElement.GetProperty("errors").EnumerateArray()
            .Select(item => item.GetProperty("field").GetString()).ToHashSet(StringComparer.Ordinal);
        CollectionAssert.Contains(fields, "dataset");
        CollectionAssert.Contains(fields, "symbols");
        CollectionAssert.Contains(fields, "resolution");
    }

    [Test]
    [Category("RealBacktest")]
    public async Task RealLocalBacktestCompletesAndOpensThroughTheResultsApi()
    {
        var roots = BacktestTestSupport.NewScratch("real-run");
        var dotnet = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".dotnet", "dotnet");
        var overrides = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Studio:Roots:LeanCheckout"] = BacktestTestSupport.RepoRoot,
            ["Studio:Roots:Data"] = Path.Combine(BacktestTestSupport.RepoRoot, "Data"),
            ["Studio:Backtests:LauncherKind"] = "dotnet",
            ["Studio:Backtests:LauncherAssembly"] = "Launcher/bin/Release/QuantConnect.Lean.Launcher.dll",
            ["Studio:Backtests:LauncherConfig"] = "Launcher/config.json",
            ["Studio:Backtests:AlgorithmAssembly"] = "Launcher/bin/Release/QuantConnect.Algorithm.CSharp.dll",
            ["Studio:Backtests:WorkingDirectory"] = "Launcher/bin/Release",
            ["Studio:Backtests:DotnetPath"] = dotnet,
            ["Studio:Backtests:TimeoutSeconds"] = "180"
        };
        await using var host = await BacktestHostFixture.StartAsync(roots, overrides);

        var settings = BacktestTestSupport.Settings();
        settings.StartDate = "2013-10-07";
        settings.EndDate = "2013-10-07";
        settings.Resolution = "Minute";
        settings.CaptureCharts = new ChartCaptureSettings
        {
            Enabled = true, Symbols = new[] { "SPY" }, Indicators = new[] { "SMA" }
        };
        var response = await host.PostAsync("/api/backtests", settings);
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode,
            await response.Content.ReadAsStringAsync());
        using var started = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var id = started.RootElement.GetProperty("id").GetString() ?? string.Empty;
        Assert.IsNotEmpty(id);

        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, seconds: 180);
        Assert.AreEqual(RunStatus.Completed, manifest.Status,
            $"code: {manifest.FailureCode}; tail: {string.Join(" | ", manifest.Events.TakeLast(3).Select(item => item.Code))}");
        Assert.AreEqual(BacktestTestSupport.Strategy.Split('.').Last(),
            manifest.Strategy.Split('.').Last());
        Assert.AreEqual("Minute", manifest.Resolution);
        Assert.AreEqual(1m, manifest.MarginFactor);
        StringAssert.StartsWith("sha256:", manifest.BuildDigest);
        Assert.AreEqual(BacktestTestSupport.Strategy, manifest.BuiltType);
        Assert.IsTrue(manifest.Requested.ChartCapture!.Enabled);
        CollectionAssert.AreEqual(new[] { "SPY" }, manifest.Requested.ChartCapture.Symbols);
        CollectionAssert.AreEqual(new[] { "SMA" }, manifest.Requested.ChartCapture.Indicators);
        var runView = await host.Client.GetFromJsonAsync<JsonElement>($"/api/runs/{id}");
        Assert.IsTrue(runView.GetProperty("requested").GetProperty("chartCapture").GetProperty("enabled").GetBoolean());
        Assert.IsFalse(runView.GetProperty("passedParameters").EnumerateObject().Any(item => item.Name.StartsWith("wl-charts-max-", StringComparison.Ordinal)));

        // The completed run opens through A2's read-only importer, including its own ScoreCard storage.
        var result = await host.Client.GetAsync($"/api/results/{id}");
        Assert.AreEqual(HttpStatusCode.OK, result.StatusCode, await result.Content.ReadAsStringAsync());
        var document = await result.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("available", document.GetProperty("scoreCard").GetProperty("availability").GetString());
        StringAssert.Contains("WL_NetProfit", (await result.Content.ReadAsStringAsync()));

        var runDirectory = Path.Combine(roots.Results, id);
        Assert.IsTrue(File.Exists(Path.Combine(runDirectory, "storage", "wl-scorecard", "closed-trades.json")));
        Assert.IsTrue(File.Exists(Path.Combine(runDirectory, "storage", "wl-scorecard", "nsf-positions.json")));

        var chartListResponse = await host.Client.GetAsync($"/api/results/{id}/charts");
        Assert.AreEqual(HttpStatusCode.OK, chartListResponse.StatusCode);
        using var chartList = JsonDocument.Parse(await chartListResponse.Content.ReadAsStringAsync());
        var chartKey = chartList.RootElement.GetProperty("symbols")[0].GetProperty("key").GetString();
        var chartResponse = await host.Client.GetAsync($"/api/results/{id}/charts/{chartKey}");
        Assert.AreEqual(HttpStatusCode.OK, chartResponse.StatusCode);
        using var chart = JsonDocument.Parse(await chartResponse.Content.ReadAsStringAsync());
        Assert.Greater(chart.RootElement.GetProperty("bars").GetArrayLength(), 0,
            "a real-engine run with chart capture must return bars from the chart API");
    }
}
