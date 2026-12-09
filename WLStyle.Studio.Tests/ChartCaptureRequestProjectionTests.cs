using System.Text.Json;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;

namespace QuantConnect.WLStyle.Studio.Tests;

[TestFixture]
public sealed class ChartCaptureRequestProjectionTests
{
    private static readonly ProjectionContext Context = new(
        new Dictionary<string, StrategyDescriptor>(), string.Empty);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new ChartCaptureRequestConverter() }
    };

    [Test]
    public void DisabledCaptureProjectsAsDisabledWithEmptyLists()
    {
        var view = Project("""{"enabled":false,"symbols":[],"indicators":[]}""");
        AssertDisabled(view.Requested.ChartCapture);
    }

    [Test]
    public void OldManifestWithoutChartCaptureProjectsAsDisabled()
    {
        var view = Project(null);
        AssertDisabled(view.Requested.ChartCapture);
    }

    [TestCase("{\"enabled\":true,\"symbols\":[\"SPY\",\"QQQ\",\"IWM\",\"DIA\",\"AAPL\",\"MSFT\",\"NVDA\",\"TSLA\",\"META\"],\"indicators\":[]}")]
    [TestCase("{\"enabled\":true,\"symbols\":[\"SPY\"],\"indicators\":[\"UNKNOWN\"]}")]
    [TestCase("{\"enabled\":true,\"symbols\":[\"SPY\"],\"indicators\":[\"SMA\",\"SMA\"]}")]
    [TestCase("{\"enabled\":\"true\",\"symbols\":[\"SPY\"],\"indicators\":[\"SMA\"]}")]
    [TestCase("{\"enabled\":true,\"symbols\":[\"SPY\"],\"indicators\":[1]}")]
    [TestCase("{\"enabled\":true,\"symbols\":[\"xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx\"],\"indicators\":[]}")]
    public void TamperedCaptureProjectsDisabledWithoutThrowing(string capture)
    {
        var view = Project(capture);
        AssertDisabled(view.Requested.ChartCapture);
    }

    [Test]
    public void RunPageUsesTextNodesForCaptureSummary()
    {
        var scriptPath = Path.Combine(BacktestTestSupport.RepoRoot, "WLStyle.Studio", "wwwroot", "backtest", "backtest.js");
        var script = File.ReadAllText(scriptPath);
        StringAssert.Contains("'chart capture': manifest.requested?.chartCapture?.enabled", script);
        StringAssert.Contains("dd.textContent = String(value ?? 'unknown')", script);
        Assert.IsFalse(script.Contains("innerHTML", StringComparison.Ordinal));
    }

    private static RunView Project(string? capture)
    {
        var requested = capture == null ? "{}" : "{\"chartCapture\":" + capture + "}";
        var json = "{\"schemaVersion\":2,\"id\":\"run\",\"status\":\"queued\",\"phase\":\"queued\",\"requested\":"
            + requested + "}";
        var manifest = JsonSerializer.Deserialize<RunManifest>(json, Json)!;
        return RunView.From(manifest, "run", Context, persistenceFault: false);
    }

    private static void AssertDisabled(ChartCaptureRequest? capture)
    {
        Assert.NotNull(capture);
        Assert.IsFalse(capture!.Enabled);
        Assert.AreEqual(0, capture.Symbols.Length);
        Assert.AreEqual(0, capture.Indicators.Length);
    }
}
