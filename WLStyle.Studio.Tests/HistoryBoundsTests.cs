using System.Net;
using System.Text.Json;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.History;
using static QuantConnect.WLStyle.Studio.Tests.HistoryTestSupport;

namespace QuantConnect.WLStyle.Studio.Tests;

[TestFixture]
public class HistoryBoundsTests
{
    private static readonly IReadOnlyList<HistoryCurveSpec> Two = new[]
    {
        new HistoryCurveSpec("2013-10-07T10:00:00Z", 100m, 0m, 0m),
        new HistoryCurveSpec("2013-10-07T10:05:00Z", 110m, -1m, -0.01m)
    };

    [Test]
    public async Task ListIsPagedWithHeadersAndStrictFilterErrors()
    {
        await using var host = await Host.StartAsync();
        foreach (var id in new[] { "r1", "r2", "r3", "r4", "r5" })
        {
            Stage(host.Scratch, new HistoryRunSpec(id));
        }
        SetImportCalls(0);
        var page = await host.Client.GetAsync("/api/history?offset=0&limit=2&sort=id-asc");
        Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
        Assert.AreEqual("5", page.Headers.GetValues("X-Total-Count").Single());
        Assert.AreEqual("2", page.Headers.GetValues("X-Limit").Single());
        CollectionAssert.AreEqual(new[] { "r1", "r2" }, Ids(Parse(await page.Content.ReadAsStringAsync())));
        Assert.AreEqual(5, GetImportCalls(), "each visible run is imported once per list");

        var second = await host.Client.GetAsync("/api/history?offset=2&limit=2&sort=id-asc");
        CollectionAssert.AreEqual(new[] { "r3", "r4" }, Ids(Parse(await second.Content.ReadAsStringAsync())));

        foreach (var bad in new[]
                 {
                     "/api/history?limit=0", "/api/history?limit=201", "/api/history?offset=-1",
                     "/api/history?from=10/07/2013", "/api/history?from=2013-10-09&to=2013-10-07",
                     "/api/history?sort=unknown", "/api/history?parameter=bad",
                     "/api/history?resultHash=xyz", "/api/history?limit=2&limit=3",
                     "/api/history?from=", "/api/history?status=", "/api/history?to=9999-12-31"
                 })
        {
            var response = await host.Client.GetAsync(bad);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, bad);
            var body = Parse(await response.Content.ReadAsStringAsync());
            Assert.AreEqual("invalid filter", body.Get("error").GetString(), bad);
            Assert.IsTrue(body.TryGetProperty("field", out _), bad);
        }
    }

    [Test]
    public async Task AnOverBudgetResultsRootIsRefusedBeforeImport()
    {
        await using var host = await Host.StartAsync();
        for (var index = 0; index < MaxScannedRunsBudget + 1; index++)
        {
            Directory.CreateDirectory(Path.Combine(host.Scratch.Results, "bulk-" + index.ToString("D4")));
        }
        SetImportCalls(0);
        var refused = await host.Client.GetAsync("/api/history");
        Assert.AreEqual(HttpStatusCode.BadRequest, refused.StatusCode, await refused.Content.ReadAsStringAsync());
        var body = Parse(await refused.Content.ReadAsStringAsync());
        Assert.AreEqual("invalid filter", body.Get("error").GetString());
        Assert.AreEqual("filter", body.Get("field").GetString());
        StringAssert.Contains("too broad", body.Get("reason").GetString());
        Assert.AreEqual(0, GetImportCalls(), "an over-budget root never imports");
    }

    [Test]
    public async Task DateOnlyToIsAnExclusiveNextDayBoundaryAndUnknownDatesDoNotMatch()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("on-the-day", Start: "2013-10-07T12:00:00Z"));
        Stage(host.Scratch, new HistoryRunSpec("next-midnight", Start: "2013-10-08T00:00:00Z"));
        Stage(host.Scratch, new HistoryRunSpec("unknown-date", Start: "not-a-date", End: "not-a-date"));
        Stage(host.Scratch, new HistoryRunSpec("exact-instant",
            Start: "2013-10-07T12:00:00Z", End: "2013-10-07T12:00:00Z"));

        var rows = Ids(Parse(await host.Client.GetStringAsync(
            "/api/history?from=2013-10-07&to=2013-10-07&sort=id-asc")));
        CollectionAssert.AreEqual(new[] { "exact-instant", "on-the-day" }, rows);

        // Exact timestamps are inclusive at both ends; equal bounds are a valid one-instant window.
        var exact = Ids(Parse(await host.Client.GetStringAsync(
            "/api/history?from=2013-10-07T12:00:00Z&to=2013-10-07T12:00:00Z&sort=id-asc")));
        CollectionAssert.AreEqual(new[] { "exact-instant", "on-the-day" }, exact);
    }

    [Test]
    public async Task ComparePagingReportsTotalAndTruncationWithoutDownsampling()
    {
        await using var host = await Host.StartAsync();
        var points = Enumerable.Range(0, 20).Select(index =>
            new HistoryCurveSpec(
                "2013-10-07T" + (10 + index / 60).ToString("00") + ":"
                + (index % 60).ToString("00") + ":00Z", 100m + index, 0m, 0m)).ToArray();
        Stage(host.Scratch, new HistoryRunSpec("long-a", Curve: points));
        Stage(host.Scratch, new HistoryRunSpec("long-b", Curve: points));

        var data = Parse(await host.Client.GetStringAsync(
            "/api/history/compare?a=long-a&b=long-b&offset=5&limit=5"));
        var curves = data.Get("curves");
        Assert.AreEqual(20, curves.Get("totalPoints").GetInt32());
        Assert.AreEqual(5, curves.Get("offset").GetInt32());
        Assert.AreEqual(5, curves.Get("points").EnumerateArray().Count());
        Assert.IsTrue(curves.Get("truncated").GetBoolean());
        Assert.IsTrue(curves.Get("warnings").Strings().Any(w => w.Contains("CURVE_TRUNCATED")));
        Assert.AreEqual(20, data.Get("coverage").Get("curveCommonCount").GetInt32(),
            "coverage is computed from the full join, independent of paging");
    }

    [Test]
    public async Task DenseAlternatingGapsAreCappedAndStillCounted()
    {
        await using var host = await Host.StartAsync();
        // Alternating one-sided samples create one gap per point; paging must not drop the total.
        var left = Enumerable.Range(0, 120).Where(index => index % 2 == 0)
            .Select(index => new HistoryCurveSpec(
                "2013-10-07T10:" + (index / 2).ToString("00") + ":00Z", 100m + index, 0m, 0m)).ToArray();
        var right = Enumerable.Range(0, 120).Where(index => index % 2 == 1)
            .Select(index => new HistoryCurveSpec(
                "2013-10-07T10:" + (index / 2).ToString("00") + ":30Z", 200m + index, 0m, 0m)).ToArray();
        Stage(host.Scratch, new HistoryRunSpec("gap-a", Curve: left));
        Stage(host.Scratch, new HistoryRunSpec("gap-b", Curve: right));

        var data = Parse(await host.Client.GetStringAsync(
            "/api/history/compare?a=gap-a&b=gap-b&offset=0&limit=1"));
        var curves = data.Get("curves");
        Assert.AreEqual(1, curves.Get("points").EnumerateArray().Count());
        Assert.IsTrue(curves.Get("truncated").GetBoolean());
        Assert.AreEqual(120, curves.Get("totalGaps").GetInt32());
        Assert.AreEqual(MaxGapSegments, curves.Get("gaps").EnumerateArray().Count());
        Assert.IsTrue(curves.Get("gapsTruncated").GetBoolean());
        Assert.IsTrue(curves.Get("warnings").Strings().Any(w => w.Contains("GAPS_TRUNCATED")));
    }

    [Test]
    public async Task StrictUnitsMalformedValuesAndCurrencyIdentityControlDeltas()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("money-a", Statistics: new Dictionary<string, string>
        {
            ["Total Fees"] = "$1,000.00"
        }, Curve: Two));
        Stage(host.Scratch, new HistoryRunSpec("money-b", Statistics: new Dictionary<string, string>
        {
            ["Total Fees"] = "$2,000.00"
        }, Curve: Two));
        Stage(host.Scratch, new HistoryRunSpec("malformed", Statistics: new Dictionary<string, string>
        {
            ["Total Fees"] = "$1,2"
        }, Curve: Two));
        Stage(host.Scratch, new HistoryRunSpec("other-currency", AccountCurrency: "EUR",
            Statistics: new Dictionary<string, string> { ["Total Fees"] = "$9.00" }, Curve: Two));
        Stage(host.Scratch, new HistoryRunSpec("unknown-currency-a", AccountCurrency: "",
            Statistics: new Dictionary<string, string> { ["Total Fees"] = "$1.00" }, Curve: Two));
        Stage(host.Scratch, new HistoryRunSpec("unknown-currency-b", AccountCurrency: "",
            Statistics: new Dictionary<string, string> { ["Total Fees"] = "$2.00" }, Curve: Two));
        Stage(host.Scratch, new HistoryRunSpec("overflow-a", Statistics: new Dictionary<string, string>
        {
            ["WL_WinRatePct"] = "79228162514264337593543950335%"
        }, Curve: Two));
        Stage(host.Scratch, new HistoryRunSpec("overflow-b", Statistics: new Dictionary<string, string>
        {
            ["WL_WinRatePct"] = "-1%"
        }, Curve: Two));

        var metrics = Parse(await host.Client.GetStringAsync(
            "/api/history/compare?a=money-a&b=money-b")).Get("metrics").EnumerateArray()
            .ToDictionary(item => item.Get("key").GetString());
        var money = metrics["lean:Total Fees"];
        Assert.AreEqual(1000m, money.Get("delta").GetDecimal());
        Assert.AreEqual("currency", money.Get("deltaUnit").GetString());

        var malformed = Parse(await host.Client.GetStringAsync(
            "/api/history/compare?a=malformed&b=money-a")).Get("metrics").EnumerateArray()
            .Single(item => item.Get("key").GetString() == "lean:Total Fees");
        Assert.AreEqual("value-not-numeric", malformed.Get("reason").GetString());
        Assert.IsTrue(malformed.Get("delta").ValueKind == JsonValueKind.Null);
        Assert.IsTrue(malformed.Get("warnings").Strings().Any(w => w.Contains("VALUE_NOT_NUMERIC")));

        var crossCurrency = Parse(await host.Client.GetStringAsync(
            "/api/history/compare?a=money-a&b=other-currency")).Get("metrics").EnumerateArray()
            .Single(item => item.Get("key").GetString() == "lean:Total Fees");
        Assert.AreEqual("currency-mismatch", crossCurrency.Get("reason").GetString());
        Assert.IsTrue(crossCurrency.Get("delta").ValueKind == JsonValueKind.Null);

        var bothUnknown = Parse(await host.Client.GetStringAsync(
            "/api/history/compare?a=unknown-currency-a&b=unknown-currency-b")).Get("metrics")
            .EnumerateArray().Single(item => item.Get("key").GetString() == "lean:Total Fees");
        Assert.AreEqual("currency-unknown", bothUnknown.Get("reason").GetString());
        Assert.IsTrue(bothUnknown.Get("delta").ValueKind == JsonValueKind.Null);

        var overflow = Parse(await host.Client.GetStringAsync(
            "/api/history/compare?a=overflow-a&b=overflow-b")).Get("metrics")
            .EnumerateArray().Single(item => item.Get("key").GetString() == "wl:WL_WinRatePct");
        Assert.AreEqual("overflow", overflow.Get("reason").GetString());
        Assert.IsTrue(overflow.Get("delta").ValueKind == JsonValueKind.Null);
    }

    [Test]
    public async Task DuplicatesAndNoOverlapAreDerivedFromTheExactJoin()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("duplicate", Curve: new[]
        {
            new HistoryCurveSpec("2013-10-07T10:00:00Z", 100m, 0m, 0m),
            new HistoryCurveSpec("2013-10-07T10:00:00Z", 101m, 0m, 0m)
        }));
        Stage(host.Scratch, new HistoryRunSpec("apart", Curve: new[]
        {
            new HistoryCurveSpec("2013-10-08T10:00:00Z", 200m, 0m, 0m)
        }));

        var duplicate = Parse(await host.Client.GetStringAsync(
            "/api/history/compare?a=duplicate&b=apart"));
        Assert.AreEqual(1, duplicate.Get("coverage").Get("curveAmbiguousTimes").GetInt32(),
            "one extra row at an existing timestamp is one ambiguous time");
        Assert.IsFalse(duplicate.Get("coverage").Get("curvesComparable").GetBoolean());
        Assert.IsTrue(duplicate.Get("coverage").Get("warnings").Strings()
            .Any(w => w.Contains("DUPLICATE_TIMESTAMPS")));
        Assert.IsTrue(duplicate.Get("coverage").Get("warnings").Strings()
            .Any(w => w.Contains("NO_COMMON_TIMESTAMPS")));
    }

    [Test]
    public async Task TradeDifferencesUseKeyedSetsAndUnknownIsNotZero()
    {
        await using var host = await Host.StartAsync();
        var trade = new HistoryTradeSpec("SPY", "2013-10-07T10:00:00Z", "2013-10-07T11:00:00Z",
            1m, 2m, 0.5m);
        Stage(host.Scratch, new HistoryRunSpec("trade-a", Curve: Two,
            Trades: new[] { trade, trade }));
        Stage(host.Scratch, new HistoryRunSpec("trade-b", Curve: Two,
            Trades: new[] { trade with { NetProfit = 9m } }));
        Stage(host.Scratch, new HistoryRunSpec("price-only", Curve: Two,
            Trades: new[] { trade with { EntryPrice = 10m, ExitPrice = 11m } }));
        Stage(host.Scratch, new HistoryRunSpec("no-trades", Curve: null));

        var diff = Parse(await host.Client.GetStringAsync(
            "/api/history/compare?a=trade-a&b=trade-b")).Get("trades");
        Assert.AreEqual(1, diff.Get("commonTrades").GetInt32());
        Assert.AreEqual(1, diff.Get("onlyTradesInA").GetInt32());
        Assert.AreEqual(1, diff.Get("differingKeys").GetInt32());
        Assert.AreEqual(3, diff.Get("differingDetails").GetInt32(),
            "two A copies of detail X vs one B copy of detail Y is three unmatched multiset rows");
        Assert.AreEqual(1, diff.Get("ambiguousMatches").GetInt32());
        Assert.IsTrue(diff.Get("unavailableReasons").Strings()
            .Any(reason => reason.Contains("several trades")));

        var priceOnly = Parse(await host.Client.GetStringAsync(
            "/api/history/compare?a=trade-b&b=price-only")).Get("trades");
        Assert.AreEqual(1, priceOnly.Get("differingKeys").GetInt32(),
            "a price-only change is still a differing detail, not zero");
        Assert.AreEqual(2, priceOnly.Get("differingDetails").GetInt32());

        var unknown = Parse(await host.Client.GetStringAsync(
            "/api/history/compare?a=no-trades&b=trade-a")).Get("trades");
        Assert.IsTrue(unknown.Get("commonTrades").ValueKind == JsonValueKind.Null);
        Assert.IsTrue(unknown.Get("onlyTradesInA").ValueKind == JsonValueKind.Null);
        Assert.IsFalse(unknown.Get("comparable").GetBoolean());
        Assert.IsTrue(unknown.Get("unavailableReasons").Strings()
            .Any(reason => reason.Contains("unavailable")));
    }

    [Test]
    public async Task TradesSavedBeforeExcursionsMatchARerunThatOnlyAddsThem()
    {
        await using var host = await Host.StartAsync();
        var legacy = new HistoryTradeSpec("SPY", "2013-10-07T10:00:00Z", "2013-10-07T11:00:00Z",
            1m, 2m, 0.5m);
        var recorded = legacy with { Mae = -1.5m, Mfe = 0.4m, MaePercent = -1.25m, MfePercent = 0.3m };
        var recordedZero = legacy with { Mae = 0m, Mfe = 0.4m, MaePercent = 0m, MfePercent = 0.3m };
        var otherMae = recorded with { Mae = -2.5m, MaePercent = -2m };
        // A non-positive entry has no percentage. The currency excursions are still recorded, and a
        // difference in them must survive even though the percent keys are absent on both sides.
        var percentAbsentA = legacy with { EntryPrice = 0m, Mae = -1m, Mfe = 1m };
        var percentAbsentB = percentAbsentA with { Mae = -2m };

        Stage(host.Scratch, new HistoryRunSpec("old", Curve: Two, Trades: new[] { legacy }));
        Stage(host.Scratch, new HistoryRunSpec("rerun", Curve: Two, Trades: new[] { recorded }));
        Stage(host.Scratch, new HistoryRunSpec("zero", Curve: Two, Trades: new[] { recordedZero }));
        Stage(host.Scratch, new HistoryRunSpec("moved", Curve: Two, Trades: new[] { otherMae }));
        Stage(host.Scratch, new HistoryRunSpec("profit", Curve: Two,
            Trades: new[] { legacy with { NetProfit = 9m } }));
        Stage(host.Scratch, new HistoryRunSpec("pct-a", Curve: Two, Trades: new[] { percentAbsentA }));
        Stage(host.Scratch, new HistoryRunSpec("pct-b", Curve: Two, Trades: new[] { percentAbsentB }));

        var sameTrade = Parse(await host.Client.GetStringAsync(
            "/api/history/compare?a=old&b=rerun")).Get("trades");
        Assert.AreEqual(1, sameTrade.Get("commonTrades").GetInt32());
        Assert.AreEqual(0, sameTrade.Get("differingKeys").GetInt32(),
            "an older row is not changed merely because the re-run recorded excursions");
        Assert.AreEqual(0, sameTrade.Get("differingDetails").GetInt32());

        var zeroVersusAbsent = Parse(await host.Client.GetStringAsync(
            "/api/history/compare?a=old&b=zero")).Get("trades");
        Assert.AreEqual(0, zeroVersusAbsent.Get("differingDetails").GetInt32(),
            "a recorded zero is not a difference against a row that has no excursion fields");

        var bothRecorded = Parse(await host.Client.GetStringAsync(
            "/api/history/compare?a=rerun&b=moved")).Get("trades");
        Assert.AreEqual(1, bothRecorded.Get("differingKeys").GetInt32());
        Assert.AreEqual(2, bothRecorded.Get("differingDetails").GetInt32(),
            "when both sides recorded excursions, a different MAE is a real detail change");

        var profit = Parse(await host.Client.GetStringAsync(
            "/api/history/compare?a=profit&b=rerun")).Get("trades");
        Assert.AreEqual(2, profit.Get("differingDetails").GetInt32(),
            "dropping unrecorded excursions must not hide a net-profit change");

        var percentAbsent = Parse(await host.Client.GetStringAsync(
            "/api/history/compare?a=pct-a&b=pct-b")).Get("trades");
        Assert.AreEqual(2, percentAbsent.Get("differingDetails").GetInt32(),
            "a missing percent on both sides does not drop a recorded MAE difference");
    }

    [Test]
    public async Task TradesSavedBeforeSourcesMatchARerunThatOnlyAddsThem()
    {
        await using var host = await Host.StartAsync();
        var legacy = new HistoryTradeSpec("SPY", "2013-10-07T10:00:00Z", "2013-10-07T11:00:00Z",
            1m, 2m, 0.5m);
        var sourced = legacy with
        {
            EntrySource = new HistorySourceSpec("SmaCrossWLStyle.cs", 42),
            ExitSource = new HistorySourceSpec("SmaCrossWLStyle.cs", 87)
        };
        var entryOnly = legacy with { EntrySource = new HistorySourceSpec("SmaCrossWLStyle.cs", 42) };
        var movedExit = sourced with { ExitSource = new HistorySourceSpec("SmaCrossWLStyle.cs", 88) };

        Stage(host.Scratch, new HistoryRunSpec("no-sources", Curve: Two, Trades: new[] { legacy }));
        Stage(host.Scratch, new HistoryRunSpec("sourced", Curve: Two, Trades: new[] { sourced }));
        Stage(host.Scratch, new HistoryRunSpec("entry-only", Curve: Two, Trades: new[] { entryOnly }));
        Stage(host.Scratch, new HistoryRunSpec("moved-exit", Curve: Two, Trades: new[] { movedExit }));

        var added = Parse(await host.Client.GetStringAsync(
            "/api/history/compare?a=no-sources&b=sourced")).Get("trades");
        Assert.AreEqual(1, added.Get("commonTrades").GetInt32());
        Assert.AreEqual(0, added.Get("differingDetails").GetInt32(),
            "an older row is not changed merely because the re-run recorded sources");

        var half = Parse(await host.Client.GetStringAsync(
            "/api/history/compare?a=entry-only&b=sourced")).Get("trades");
        Assert.AreEqual(0, half.Get("differingDetails").GetInt32(),
            "a source one side never recorded is dropped on its own, without dropping the other");

        var moved = Parse(await host.Client.GetStringAsync(
            "/api/history/compare?a=sourced&b=moved-exit")).Get("trades");
        Assert.AreEqual(1, moved.Get("differingKeys").GetInt32(),
            "the strategy line that placed an order is a detail once both sides recorded one");
        Assert.AreEqual(2, moved.Get("differingDetails").GetInt32());
    }

    [Test]
    public async Task CompareErrorsNameTheCorrectRunAndUseOneJsonShape()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("present", Curve: Two));

        var missingA = await host.Client.GetAsync("/api/history/compare?a=absent&b=present");
        Assert.AreEqual(HttpStatusCode.NotFound, missingA.StatusCode);
        Assert.AreEqual("absent",
            Parse(await missingA.Content.ReadAsStringAsync()).Get("id").GetString());
        var missingB = await host.Client.GetAsync("/api/history/compare?a=present&b=absent");
        Assert.AreEqual(HttpStatusCode.NotFound, missingB.StatusCode);
        Assert.AreEqual("absent",
            Parse(await missingB.Content.ReadAsStringAsync()).Get("id").GetString());

        foreach (var query in new[]
                 {
                     "/api/history/compare?b=present", "/api/history/compare?a=present&a=present&b=present",
                     "/api/history/compare?a=bad%20id&b=present", "/api/history/compare?a=present&b=present&limit=0"
                 })
        {
            var response = await host.Client.GetAsync(query);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, query);
            var body = Parse(await response.Content.ReadAsStringAsync());
            Assert.IsTrue(body.TryGetProperty("error", out _), query);
            Assert.IsTrue(body.TryGetProperty("reason", out _), query);
            Assert.IsFalse(body.ToString().Contains("/home/"), query);
            Assert.IsFalse(body.ToString().Contains("at QuantConnect", StringComparison.Ordinal), query);
        }
    }

    private static string[] Ids(JsonElement list) =>
        list.EnumerateArray().Select(item => item.Get("id").GetString()).ToArray();

    /// <summary>Reflective seams keep this file compilable against the reviewed commit.</summary>
    private const int MaxGapSegments = 100;
    private const int MaxScannedRunsBudget = 2000;

    private static void SetImportCalls(int value)
    {
        var property = typeof(HistoryCatalog).GetProperty("ImportCalls",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Public);
        Assert.IsNotNull(property, "HistoryCatalog.ImportCalls seam is absent from this build.");
        property!.SetValue(null, value);
    }

    private static int GetImportCalls()
    {
        var property = typeof(HistoryCatalog).GetProperty("ImportCalls",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Public);
        Assert.IsNotNull(property, "HistoryCatalog.ImportCalls seam is absent from this build.");
        return (int)property!.GetValue(null)!;
    }
}
