using System.Net;
using System.Text.Json;
using NUnit.Framework;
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
        var page = await host.Client.GetAsync("/api/history?offset=0&limit=2&sort=id-asc");
        Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
        Assert.AreEqual("5", page.Headers.GetValues("X-Total-Count").Single());
        Assert.AreEqual("2", page.Headers.GetValues("X-Limit").Single());
        CollectionAssert.AreEqual(new[] { "r1", "r2" }, Ids(Parse(await page.Content.ReadAsStringAsync())));

        var second = await host.Client.GetAsync("/api/history?offset=2&limit=2&sort=id-asc");
        CollectionAssert.AreEqual(new[] { "r3", "r4" }, Ids(Parse(await second.Content.ReadAsStringAsync())));

        foreach (var bad in new[]
                 {
                     "/api/history?limit=0", "/api/history?limit=201", "/api/history?offset=-1",
                     "/api/history?from=10/07/2013", "/api/history?from=2013-10-09&to=2013-10-07",
                     "/api/history?sort=unknown", "/api/history?parameter=bad",
                     "/api/history?resultHash=xyz", "/api/history?limit=2&limit=3"
                 })
        {
            var response = await host.Client.GetAsync(bad);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, bad);
            Assert.AreEqual("invalid filter",
                Parse(await response.Content.ReadAsStringAsync()).Get("error").GetString(), bad);
        }
    }

    [Test]
    public async Task DateOnlyToIsAnExclusiveNextDayBoundaryAndUnknownDatesDoNotMatch()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("on-the-day", Start: "2013-10-07T12:00:00Z"));
        Stage(host.Scratch, new HistoryRunSpec("next-midnight", Start: "2013-10-08T00:00:00Z"));
        Stage(host.Scratch, new HistoryRunSpec("unknown-date", Start: "not-a-date", End: "not-a-date"));

        var rows = Ids(Parse(await host.Client.GetStringAsync(
            "/api/history?from=2013-10-07&to=2013-10-07&sort=id-asc")));
        CollectionAssert.AreEqual(new[] { "on-the-day" }, rows);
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
        Stage(host.Scratch, new HistoryRunSpec("no-trades", Curve: null));

        var diff = Parse(await host.Client.GetStringAsync(
            "/api/history/compare?a=trade-a&b=trade-b")).Get("trades");
        Assert.AreEqual(1, diff.Get("commonKeys").GetInt32());
        Assert.AreEqual(1, diff.Get("onlyInA").GetInt32());
        Assert.AreEqual(1, diff.Get("differingFields").GetInt32());
        Assert.AreEqual(1, diff.Get("ambiguousMatches").GetInt32());

        var unknown = Parse(await host.Client.GetStringAsync(
            "/api/history/compare?a=no-trades&b=trade-a")).Get("trades");
        Assert.IsTrue(unknown.Get("commonKeys").ValueKind == JsonValueKind.Null);
        Assert.IsTrue(unknown.Get("onlyInA").ValueKind == JsonValueKind.Null);
        Assert.IsFalse(unknown.Get("comparable").GetBoolean());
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
}
