using System.Text.Json;
using System.Text.RegularExpressions;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Tests;

[TestFixture]
public sealed class ChartCaptureRequestProjectionTests
{
    private static readonly ProjectionContext Context = new(
        new Dictionary<string, StrategyDescriptor>(), string.Empty);

    [Test]
    public void DisabledCaptureLoadedFromManifestProjectsAsDisabledWithEmptyLists()
    {
        var view = LoadAndProject("""{"enabled":false,"symbols":[],"indicators":[]}""");
        AssertDisabled(view.Requested.ChartCapture);
    }

    [Test]
    public void OldManifestWithoutChartCaptureKeepsRequestedSettingsUnavailable()
    {
        var view = LoadAndProject(null, schemaVersion: 1,
            requested: """{"symbols":["SPY"],"resolution":"Minute","start":"2013-10-07","end":"2013-10-08","cash":"100000","margin":"1","sizer":"Quantity","sizerAmount":"","commission":"0","slippage":"0","parameters":{}}""");
        AssertDisabled(view.Requested.ChartCapture);
        Assert.AreEqual(RunView.Unavailable, view.Requested.Resolution);
        Assert.AreEqual(RunView.Unavailable, view.Requested.Start);
        Assert.AreEqual(RunView.Unavailable, view.Requested.End);
        Assert.AreEqual(RunView.Unavailable, view.Requested.Cash);
    }

    [TestCase("2U")]
    [TestCase("SPY")]
    [TestCase("BRK.B")]
    [TestCase("SPY-EXTRA")]
    [TestCase("ABCDEFGHIJKLMNOP")]
    public void ChartSymbolsAdmittedByTheEngineStayEnabled(string symbol)
    {
        var view = LoadAndProject($$"""{"enabled":true,"symbols":["{{symbol}}"],"indicators":["SMA"]}""");
        Assert.NotNull(view.Requested.ChartCapture);
        Assert.IsTrue(view.Requested.ChartCapture!.Enabled, symbol);
        CollectionAssert.AreEqual(new[] { symbol }, view.Requested.ChartCapture.Symbols);
        CollectionAssert.AreEqual(new[] { "SMA" }, view.Requested.ChartCapture.Indicators);
    }

    /// <summary>
    /// The projection applies the same normalization admission does: a lower-case or padded ticker
    /// is checked trimmed and upper-cased and projected in that normalized form, so the reader is
    /// shown exactly the symbol the engine's chart parser accepts.
    /// </summary>
    [TestCase("spy", "SPY")]
    [TestCase("Spy", "SPY")]
    [TestCase(" spy ", "SPY")]
    [TestCase("brk.b", "BRK.B")]
    public void ChartSymbolsAreNormalizedBeforeTheProjectionChecksThem(string raw, string expected)
    {
        var view = LoadAndProject($$"""{"enabled":true,"symbols":["{{raw}}"],"indicators":["SMA"]}""");
        Assert.NotNull(view.Requested.ChartCapture);
        Assert.IsTrue(view.Requested.ChartCapture!.Enabled, raw);
        CollectionAssert.AreEqual(new[] { expected }, view.Requested.ChartCapture.Symbols);
    }

    [TestCase("SPY_EXTRA")]
    [TestCase("ABCDEFGHIJKLMNOPQ")]
    [TestCase("$SPY")]
    public void ChartSymbolsRejectedAtAdmissionAlsoProjectDisabled(string symbol)
    {
        var view = LoadAndProject($$"""{"enabled":true,"symbols":["{{symbol}}"],"indicators":["SMA"]}""");
        AssertDisabled(view.Requested.ChartCapture);
    }

    [Test]
    public void UnreadableCaptureDeserializesToADisabledEmptyRequest()
    {
        var options = new JsonSerializerOptions { Converters = { new ChartCaptureRequestConverter() } };
        foreach (var raw in new[]
                 {
                     """{"enabled":"true","symbols":["SPY"],"indicators":[]}""",
                     """{"enabled":true,"symbols":[1],"indicators":[]}""",
                     """{"enabled":true}"""
                 })
        {
            var capture = JsonSerializer.Deserialize<ChartCaptureRequest>(raw, options);
            Assert.NotNull(capture, raw);
            Assert.IsFalse(capture!.Enabled, raw);
            Assert.AreEqual(0, capture.Symbols.Length, raw);
            Assert.AreEqual(0, capture.Indicators.Length, raw);
        }
    }

    [TestCase("{\"enabled\":true,\"symbols\":[\"SPY\",\"QQQ\",\"IWM\",\"DIA\",\"AAPL\",\"MSFT\",\"NVDA\",\"TSLA\",\"META\"],\"indicators\":[]}")]
    [TestCase("{\"enabled\":true,\"symbols\":[\"SPY\"],\"indicators\":[\"UNKNOWN\"]}")]
    [TestCase("{\"enabled\":true,\"symbols\":[\"SPY\"],\"indicators\":[\"SMA\",\"SMA\"]}")]
    [TestCase("{\"enabled\":\"true\",\"symbols\":[\"SPY\"],\"indicators\":[\"SMA\"]}")]
    [TestCase("{\"enabled\":true,\"symbols\":[\"SPY\"],\"indicators\":[1]}")]
    [TestCase("{\"enabled\":true,\"symbols\":[\"xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx\"],\"indicators\":[]}")]
    public void TamperedCaptureLoadedFromManifestProjectsDisabledWithoutThrowing(string capture)
    {
        var view = LoadAndProject(capture);
        AssertDisabled(view.Requested.ChartCapture);
    }

    [Test]
    public void WorkspaceChartCaptureNoteUsesTextNodes()
    {
        // PR4: the backtest run page this pinned is removed; the workspace chart tab renders
        // the same capture summary ("No chart was captured for: ...") with textContent only.
        var scriptPath = Path.Combine(BacktestTestSupport.RepoRoot, "WLStyle.Studio", "wwwroot", "workspace", "workspace.js");
        var script = File.ReadAllText(scriptPath);
        StringAssert.Contains("note.textContent = 'No chart was captured for: '", script);
        Assert.IsFalse(Regex.IsMatch(script, @"innerHTML\s*=(?!=)"),
            "the capture note must be rendered with textContent only");
    }

    private static RunView LoadAndProject(string? capture, int schemaVersion = RunStore.CurrentSchema, string requested = "{}")
    {
        var roots = BacktestTestSupport.NewScratch("chart-capture-manifest");
        var resolver = new RootedPathResolver(roots.Paths);
        var store = new RunStore(roots.Paths, resolver);
        store.Create(new RunManifest
        {
            Id = "run", Status = RunStatus.Queued, Phase = RunStatus.Queued,
            CreatedUtc = DateTimeOffset.UtcNow, UpdatedUtc = DateTimeOffset.UtcNow
        });
        var requestedBody = requested[..^1];
        var chart = capture == null ? "" : (requestedBody.Length > 1 ? "," : "") + "\"chartCapture\":" + capture;
        var raw = "{\"schemaVersion\":" + schemaVersion + ",\"id\":\"run\",\"status\":\"queued\",\"phase\":\"queued\",\"requested\":"
            + requestedBody + chart + "}}";
        File.WriteAllText(store.ManifestPath("run"), raw);
        var manifest = store.Load("run");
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
