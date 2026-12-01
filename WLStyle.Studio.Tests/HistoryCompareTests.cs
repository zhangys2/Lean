using System.Text.Json;
using NUnit.Framework;
using static QuantConnect.WLStyle.Studio.Tests.HistoryTestSupport;

namespace QuantConnect.WLStyle.Studio.Tests;

[TestFixture]
public class HistoryCompareTests
{
    private static readonly IReadOnlyList<HistoryCurveSpec> SharedCurve = new[]
    {
        new HistoryCurveSpec("2013-10-07T10:00:00Z", 100000m, 0m, 0m),
        new HistoryCurveSpec("2013-10-07T10:05:00Z", 100100m, -5m, -0.005m)
    };

    [Test]
    public async Task CompareEmitsUnitMismatchWarningsAndNoNumericDelta()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("with-units", Statistics: new Dictionary<string, string>
        {
            ["WL_NetProfitPct"] = "5%", ["WL_NetProfit"] = "$1,000",
            ["Total Fees"] = "$2.00", ["WL_WinRatePct"] = "10%"
        }, Curve: SharedCurve));
        Stage(host.Scratch, new HistoryRunSpec("bare-numbers", Statistics: new Dictionary<string, string>
        {
            ["WL_NetProfitPct"] = "5", ["WL_NetProfit"] = "1000",
            ["Total Fees"] = "2.00", ["WL_WinRatePct"] = "10%"
        }, Curve: SharedCurve));

        var response = await host.Client.GetAsync("/api/history/compare?a=with-units&b=bare-numbers");
        Assert.AreEqual(System.Net.HttpStatusCode.OK, response.StatusCode,
            await response.Content.ReadAsStringAsync());
        var data = Parse(await response.Content.ReadAsStringAsync());
        var metrics = data.Get("metrics").EnumerateArray()
            .ToDictionary(item => item.Get("key").GetString());

        var percent = metrics["wl:WL_NetProfitPct"];
        Assert.AreEqual("percent", percent.Get("aUnit").GetString());
        Assert.IsTrue(percent.Get("bUnit").ValueKind == JsonValueKind.Null);
        Assert.IsTrue(percent.Get("delta").ValueKind == JsonValueKind.Null,
            "a mismatch must never produce a numeric delta");
        Assert.IsFalse(percent.Get("comparable").GetBoolean());
        Assert.IsTrue(percent.Get("warnings").Strings().Any(w => w.Contains("UNIT_MISMATCH")),
            string.Join(" | ", percent.Get("warnings").Strings()));

        var currency = metrics["lean:Total Fees"];
        Assert.AreEqual("currency", currency.Get("aUnit").GetString());
        Assert.IsTrue(currency.Get("warnings").Strings().Any(w => w.Contains("UNIT_MISMATCH")));
        Assert.IsTrue(currency.Get("delta").ValueKind == JsonValueKind.Null);

        var same = metrics["wl:WL_WinRatePct"];
        Assert.IsTrue(same.Get("comparable").GetBoolean());
        Assert.AreEqual(0m, same.Get("delta").GetDecimal());
        Assert.AreEqual("percentage points", same.Get("deltaUnit").GetString());
        Assert.IsTrue(data.Get("warnings").Strings().Any(w => w.Contains("UNIT_MISMATCH")));
    }

    [Test]
    public async Task FractionalPercentagesProduceAPercentagePointDelta()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("pct-a", Statistics: new Dictionary<string, string>
        {
            ["WL_WinRatePct"] = "12.5%"
        }, Curve: SharedCurve));
        Stage(host.Scratch, new HistoryRunSpec("pct-b", Statistics: new Dictionary<string, string>
        {
            ["WL_WinRatePct"] = "13.0%"
        }, Curve: SharedCurve));

        var row = Parse(await host.Client.GetStringAsync("/api/history/compare?a=pct-a&b=pct-b"))
            .Get("metrics").EnumerateArray()
            .Single(item => item.Get("key").GetString() == "wl:WL_WinRatePct");
        Assert.IsTrue(row.Get("comparable").GetBoolean());
        Assert.AreEqual(0.5m, row.Get("delta").GetDecimal());
        Assert.AreEqual("percentage points", row.Get("deltaUnit").GetString());
        Assert.AreEqual("12.5%", row.Get("aValue").GetString());
        Assert.AreEqual("13.0%", row.Get("bValue").GetString());
    }

    [Test]
    public async Task CompareAlignsCurvesByTimeAndShowsGapsExplicitly()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("series-a", Curve: new[]
        {
            new HistoryCurveSpec("2013-10-07T10:00:00Z", 100000m, 0m, 0m),
            new HistoryCurveSpec("2013-10-07T10:05:00Z", 100100m, -5m, -0.005m),
            new HistoryCurveSpec("2013-10-07T10:10:00Z", 100050m, -10m, -0.01m)
        }));
        Stage(host.Scratch, new HistoryRunSpec("series-b", Curve: new[]
        {
            new HistoryCurveSpec("2013-10-07T10:05:00Z", 200000m, 0m, 0m),
            new HistoryCurveSpec("2013-10-07T10:15:00Z", 200100m, -7m, -0.007m)
        }));

        var data = Parse(await host.Client.GetStringAsync(
            "/api/history/compare?a=series-a&b=series-b"));
        var curves = data.Get("curves");
        var points = curves.Get("points").EnumerateArray().ToArray();
        Assert.AreEqual(4, points.Length, "one point per union timestamp, not per source row order");

        var first = points.Single(point => point.Get("timeUtc").GetString() == "2013-10-07T10:00:00Z");
        Assert.AreEqual("missing-in-b", first.Get("gap").GetString());
        Assert.IsTrue(first.Get("a").ValueKind == JsonValueKind.Object);
        Assert.IsTrue(first.Get("b").ValueKind == JsonValueKind.Null, "no value was fabricated for B");
        Assert.AreNotEqual(0m, first.Get("a").Get("equity").GetDecimal());

        var extraA = points.Single(point => point.Get("timeUtc").GetString() == "2013-10-07T10:10:00Z");
        Assert.AreEqual("missing-in-b", extraA.Get("gap").GetString());
        Assert.IsTrue(extraA.Get("b").ValueKind == JsonValueKind.Null);

        var shared = points.Single(point => point.Get("timeUtc").GetString() == "2013-10-07T10:05:00Z");
        Assert.AreEqual("none", shared.Get("gap").GetString());
        Assert.AreEqual(100100m, shared.Get("a").Get("equity").GetDecimal());
        Assert.AreEqual(200000m, shared.Get("b").Get("equity").GetDecimal());

        var last = points.Single(point => point.Get("timeUtc").GetString() == "2013-10-07T10:15:00Z");
        Assert.AreEqual("missing-in-a", last.Get("gap").GetString());
        Assert.IsTrue(last.Get("a").ValueKind == JsonValueKind.Null);
        Assert.IsTrue(last.Get("b").ValueKind == JsonValueKind.Object);

        var gaps = curves.Get("gaps").EnumerateArray().ToArray();
        Assert.AreEqual(3, gaps.Length, "each isolated missing run is its own explicit gap");
        Assert.AreEqual(2, gaps.Count(gap => gap.Get("side").GetString() == "missing-in-b"));
        Assert.AreEqual(1, gaps.Count(gap => gap.Get("side").GetString() == "missing-in-a"));
        Assert.IsFalse(curves.Get("comparable").GetBoolean());

        var coverageWarnings = data.Get("coverage").Get("warnings").Strings();
        Assert.IsTrue(coverageWarnings.Any(w => w.Contains("MISSING_SAMPLES")),
            string.Join(" | ", coverageWarnings));
        Assert.IsTrue(coverageWarnings.Any(w => w.Contains("COVERAGE_MISMATCH")),
            string.Join(" | ", coverageWarnings));
        Assert.IsTrue(coverageWarnings.Any(w => w.Contains("TIME_RANGE_MISMATCH")));
    }

    [Test]
    public async Task CompareShowsCoverageBeforeCurvesAndNeverDrawsAnUnavailableSeries()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("has-curve", Curve: SharedCurve));
        Stage(host.Scratch, new HistoryRunSpec("no-curve", Curve: null));

        var body = await host.Client.GetStringAsync("/api/history/compare?a=has-curve&b=no-curve");
        var names = Parse(body).EnumerateObject().Select(property => property.Name).ToArray();
        Assert.Less(Array.IndexOf(names, "coverage"), Array.IndexOf(names, "curves"),
            "coverage must be serialized before the aligned curve data");
        var data = Parse(body);
        var oneSided = data.Get("curves").Get("points").EnumerateArray().ToArray();
        Assert.AreEqual(2, oneSided.Length, "the available side is shown, the other is not invented");
        Assert.IsTrue(oneSided.All(point => point.Get("gap").GetString() == "missing-in-b"
                                            && point.Get("b").ValueKind == JsonValueKind.Null));
        Assert.IsFalse(data.Get("coverage").Get("curvesComparable").GetBoolean());
        Assert.IsTrue(data.Get("warnings").Strings().Any(w => w.Contains("ONE_SIDED_SERIES")));
        Assert.IsTrue(data.Get("warnings").Strings().Any(w => w.Contains("CURVE_UNAVAILABLE_IN_B")));
        Assert.IsTrue(data.Get("coverage").Get("runs").EnumerateArray()
            .Any(entry => entry.Get("runId").GetString() == "no-curve"
                          && entry.Get("section").GetString() == "equityAndDrawdownCurve"
                          && entry.Get("availability").GetString() == "unavailable"));
    }

    [Test]
    public async Task CompareReportsParameterAndConfigurationDifferences()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("config-a",
            ConfigStart: "2013-01-01T00:00:00Z", Capital: "100000",
            Parameters: new Dictionary<string, string> { ["Period"] = "10", ["Fast"] = "5" },
            Curve: SharedCurve));
        Stage(host.Scratch, new HistoryRunSpec("config-b",
            ConfigStart: "2014-01-01T00:00:00Z", Capital: "200000",
            Parameters: new Dictionary<string, string> { ["Period"] = "20", ["Slow"] = "3" },
            Curve: SharedCurve));

        var data = Parse(await host.Client.GetStringAsync(
            "/api/history/compare?a=config-a&b=config-b"));
        var parameters = data.Get("parameters").EnumerateArray()
            .ToDictionary(item => item.Get("key").GetString());
        Assert.AreEqual("changed", parameters["Period"].Get("status").GetString());
        Assert.AreEqual("10", parameters["Period"].Get("a").GetString());
        Assert.AreEqual("20", parameters["Period"].Get("b").GetString());
        Assert.AreEqual("only-in-a", parameters["Fast"].Get("status").GetString());
        Assert.AreEqual("only-in-b", parameters["Slow"].Get("status").GetString());

        var config = data.Get("configuration").EnumerateArray()
            .ToDictionary(item => item.Get("field").GetString());
        Assert.AreEqual("changed", config["StartDate"].Get("status").GetString());
        Assert.AreEqual("changed", config["StartingCapital"].Get("status").GetString());
        Assert.AreEqual("same", config["AccountCurrency"].Get("status").GetString());
        Assert.AreEqual("unavailable-both", config["MarginFactor"].Get("status").GetString());
        Assert.IsTrue(data.Get("warnings").Strings().Any(w => w.Contains("PARAMETER_CHANGED")));
        Assert.IsTrue(data.Get("warnings").Strings().Any(w => w.Contains("CONFIGURATION_CHANGED")));
    }
}
