using System.Text.Json;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Api;
using QuantConnect.WLStyle.Studio.Backtests;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// Unit tests for the chart-capture projection of the workspace runs listing
/// (WorkspaceRunsEndpoints.ProjectChartCapture): the captured symbols, the requested symbols left
/// out with their reason, and the reason nothing was captured. The reasons mirror the capture
/// defaulting exactly, including its normalization: symbols are trimmed and upper-cased before the
/// engine's ticker grammar checks them, as the run itself treats them, so a lower-case ticker the
/// run trades (spy) is captured as SPY and never named as left out.
/// </summary>
[TestFixture]
public sealed class WorkspaceRunCaptureReasonTests
{
    private static JsonElement Project(string[] requested, ChartCaptureRequest? capture)
    {
        var manifest = new RunManifest
        {
            SchemaVersion = RunStore.CurrentSchema,
            Id = "run",
            Symbols = requested,
            Requested = new RequestedSettings(requested, "", "", "", "", "", "", "", "", "",
                new Dictionary<string, string>(StringComparer.Ordinal), capture)
        };
        var projected = WorkspaceRunsEndpoints.ProjectChartCapture(manifest);
        Assert.NotNull(projected);
        return JsonSerializer.SerializeToElement(projected);
    }

    [Test]
    public void ALowerCaseTickerTheRunTradesIsCapturedNormalizedAndNeverLeftOut()
    {
        var capture = Project(new[] { "spy" }, new ChartCaptureRequest(true, new[] { "SPY" }, Array.Empty<string>()));
        Assert.IsTrue(capture.GetProperty("enabled").GetBoolean());
        Assert.AreEqual("SPY", capture.GetProperty("symbols")[0].GetString());
        Assert.AreEqual(0, capture.GetProperty("leftOut").GetArrayLength(),
            "the requested spy matches the captured SPY once normalized");
        Assert.AreEqual(JsonValueKind.Null, capture.GetProperty("offReason").ValueKind);
    }

    [Test]
    public void APaddedRequestedSymbolMatchesItsCapturedNormalizedForm()
    {
        var capture = Project(new[] { " spy " }, new ChartCaptureRequest(true, new[] { "SPY" }, Array.Empty<string>()));
        Assert.IsTrue(capture.GetProperty("enabled").GetBoolean());
        Assert.AreEqual(0, capture.GetProperty("leftOut").GetArrayLength(),
            "membership is checked on the normalized form too");
    }

    [Test]
    public void ASymbolTheGrammarRefusesEvenNormalizedIsNamedAsNotAccepted()
    {
        var capture = Project(new[] { "SPY_EXTRA" }, new ChartCaptureRequest(false, Array.Empty<string>(), Array.Empty<string>()));
        Assert.IsFalse(capture.GetProperty("enabled").GetBoolean());
        var leftOut = capture.GetProperty("leftOut").EnumerateArray().ToArray();
        Assert.AreEqual(1, leftOut.Length);
        Assert.AreEqual("SPY_EXTRA", leftOut[0].GetProperty("symbol").GetString());
        StringAssert.Contains("not accepted", leftOut[0].GetProperty("reason").GetString());
        StringAssert.Contains("ticker grammar", capture.GetProperty("offReason").GetString());
    }

    [Test]
    public void ValidSymbolsBeyondTheLimitAreNamedWithTheLimitReason()
    {
        var requested = new[] { "SPY", "QQQ", "IWM", "DIA", "AAPL", "MSFT", "NVDA", "TSLA", "META", "GOOG" };
        var capture = Project(requested,
            new ChartCaptureRequest(true, requested.Take(8).ToArray(), Array.Empty<string>()));
        Assert.IsTrue(capture.GetProperty("enabled").GetBoolean());
        var leftOut = capture.GetProperty("leftOut").EnumerateArray().ToArray();
        Assert.AreEqual(2, leftOut.Length);
        Assert.AreEqual("META", leftOut[0].GetProperty("symbol").GetString());
        Assert.AreEqual("GOOG", leftOut[1].GetProperty("symbol").GetString());
        foreach (var entry in leftOut)
        {
            StringAssert.Contains("limit of 8", entry.GetProperty("reason").GetString());
        }
    }

    [Test]
    public void NoSymbolsSaysNoneWereChosen()
    {
        var capture = Project(Array.Empty<string>(), null);
        Assert.IsFalse(capture.GetProperty("enabled").GetBoolean());
        StringAssert.Contains("no symbols were chosen", capture.GetProperty("offReason").GetString());
    }

    [Test]
    public void AValidSymbolWithCaptureDisabledSaysSo()
    {
        var capture = Project(new[] { "SPY" }, new ChartCaptureRequest(false, Array.Empty<string>(), Array.Empty<string>()));
        Assert.IsFalse(capture.GetProperty("enabled").GetBoolean());
        var leftOut = capture.GetProperty("leftOut").EnumerateArray().ToArray();
        Assert.AreEqual(1, leftOut.Length);
        StringAssert.Contains("disabled", leftOut[0].GetProperty("reason").GetString());
        StringAssert.Contains("disabled", capture.GetProperty("offReason").GetString());
    }
}
