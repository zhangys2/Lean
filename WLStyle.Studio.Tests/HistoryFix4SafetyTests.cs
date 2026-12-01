using System.Net;
using System.Net.Http;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.History;
using static QuantConnect.WLStyle.Studio.Tests.HistoryTestSupport;
using static QuantConnect.WLStyle.Studio.Tests.HistorySafetyTests;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>PR #27 FIX4: fingerprint race, curve currency, compare join budget, session-bound tokens.</summary>
[TestFixture]
public class HistoryFix4SafetyTests
{
    private static readonly IReadOnlyList<HistoryCurveSpec> Two = new[]
    {
        new HistoryCurveSpec("2013-10-07T10:00:00Z", 100000m, 0m, 0m),
        new HistoryCurveSpec("2013-10-07T11:00:00Z", 100100m, -5m, -0.005m)
    };

    [Test]
    public async Task InPlaceRewriteAtTheRenameBoundaryRefusesAsRunChanged()
    {
        await using var host = await Host.StartAsync();
        var run = Stage(host.Scratch, new HistoryRunSpec("rewrite", Curve: Curve));
        var artifact = Path.Combine(run, "result.json");
        var csrf = await host.CsrfAsync();
        var token = await Issue(host, "rewrite", csrf);
        SetSeam(typeof(RunFolderDeleter), "BeforeRenameHook", (Action<string>)(_ =>
        {
            File.WriteAllText(artifact, File.ReadAllText(artifact).Replace("Completed", "Completees",
                StringComparison.Ordinal));
        }));
        try
        {
            var refused = await Delete(host, "rewrite", csrf, token);
            Assert.AreEqual(HttpStatusCode.Conflict, refused.StatusCode, await refused.Content.ReadAsStringAsync());
            Assert.AreEqual("run-changed", await Code(refused));
            Assert.IsTrue(Directory.Exists(run), "an in-place rewrite must leave the run in place");
            Assert.AreEqual(0, Directory.Exists(Path.Combine(host.Scratch.Results, ".studio-trash"))
                ? Directory.GetDirectories(Path.Combine(host.Scratch.Results, ".studio-trash")).Length
                : 0);
        }
        finally
        {
            SetSeam(typeof(RunFolderDeleter), "BeforeRenameHook", null);
        }
    }

    [Test]
    public async Task EquityCurvesWithMismatchedOrUnknownCurrencyAreNotComparable()
    {
        await using var host = await Host.StartAsync();
        Stage(host.Scratch, new HistoryRunSpec("usd", AccountCurrency: "USD", Curve: Two));
        Stage(host.Scratch, new HistoryRunSpec("eur", AccountCurrency: "EUR", Curve: Two));
        Stage(host.Scratch, new HistoryRunSpec("unknown", AccountCurrency: "", Curve: Two));

        var mismatch = Parse(await host.Client.GetStringAsync("/api/history/compare?a=usd&b=eur"));
        Assert.IsFalse(mismatch.Get("coverage").Get("curvesComparable").GetBoolean());
        Assert.IsFalse(mismatch.Get("curves").Get("comparable").GetBoolean());
        Assert.IsTrue(mismatch.Get("coverage").Get("warnings").Strings()
            .Any(warning => warning.Contains("CURRENCY_MISMATCH", StringComparison.Ordinal)
                            && warning.Contains("USD", StringComparison.Ordinal)
                            && warning.Contains("EUR", StringComparison.Ordinal)),
            string.Join(" | ", mismatch.Get("coverage").Get("warnings").Strings()));

        var unknown = Parse(await host.Client.GetStringAsync("/api/history/compare?a=usd&b=unknown"));
        Assert.IsFalse(unknown.Get("coverage").Get("curvesComparable").GetBoolean());
        Assert.IsTrue(unknown.Get("coverage").Get("warnings").Strings()
            .Any(warning => warning.Contains("CURRENCY_MISMATCH", StringComparison.Ordinal)));
    }

    [Test]
    public async Task CompareJoinBudgetRefusesOverLimitCurvesUnlessWindowed()
    {
        await using var host = await Host.StartAsync();
        var points = Enumerable.Range(0, 5)
            .Select(index => new HistoryCurveSpec(
                $"2013-10-07T{10 + index:D2}:00:00Z", 100000m + index, 0m, 0m))
            .ToArray();
        Stage(host.Scratch, new HistoryRunSpec("wide-a", Curve: points));
        Stage(host.Scratch, new HistoryRunSpec("wide-b", Curve: points));

        var comparer = typeof(HistoryComparer);
        var previous = GetSeam<int>(comparer, "MaxIndexedPoints");
        SetSeam(comparer, "MaxIndexedPoints", 2);
        try
        {
            var refused = await host.Client.GetAsync("/api/history/compare?a=wide-a&b=wide-b");
            Assert.AreEqual(HttpStatusCode.BadRequest, refused.StatusCode, await refused.Content.ReadAsStringAsync());
            var body = Parse(await refused.Content.ReadAsStringAsync());
            Assert.AreEqual("invalid filter", body.Get("error").GetString());
            StringAssert.Contains("compare join budget", body.Get("reason").GetString());

            var windowed = await host.Client.GetAsync(
                "/api/history/compare?a=wide-a&b=wide-b&from=2013-10-07T10:00:00Z&to=2013-10-07T11:00:00Z");
            Assert.AreEqual(HttpStatusCode.OK, windowed.StatusCode, await windowed.Content.ReadAsStringAsync());
            var data = Parse(await windowed.Content.ReadAsStringAsync());
            Assert.LessOrEqual(data.Get("curves").Get("totalPoints").GetInt32(), 2);
        }
        finally
        {
            SetSeam(comparer, "MaxIndexedPoints", previous);
        }
    }

    [Test]
    public async Task DeleteTokenFromOneRemoteSessionIsRefusedForAnother()
    {
        await using var host = await Host.StartAsync(remote: true);
        Stage(host.Scratch, new HistoryRunSpec("sessioned", Curve: Curve));
        Assert.IsTrue((await host.LoginAsync()) is HttpStatusCode.OK or HttpStatusCode.NoContent);
        var csrf = await host.CsrfAsync();
        var token = await Issue(host, "sessioned", csrf);

        var (other, mutate, otherCsrf) = await host.LoginSecondSessionAsync();
        using (other)
        {
            var csrf2 = await otherCsrf();
            var refused = await other.SendAsync(mutate(HttpMethod.Delete, "/api/history/sessioned", csrf2, token, null));
            Assert.AreEqual(HttpStatusCode.Forbidden, refused.StatusCode, await refused.Content.ReadAsStringAsync());
            Assert.AreEqual("invalid confirmation token", await Code(refused));
            Assert.IsTrue(Directory.Exists(Path.Combine(host.Scratch.Results, "sessioned")));
        }

        csrf = await host.CsrfAsync();
        var deleted = await Delete(host, "sessioned", csrf, token);
        Assert.AreEqual(HttpStatusCode.OK, deleted.StatusCode, await deleted.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task TradeCountsNameTradesAndTwoKeysDoNotCollapse()
    {
        await using var host = await Host.StartAsync();
        var first = new HistoryTradeSpec("SPY", "2013-10-07T10:00:00Z", "2013-10-07T11:00:00Z",
            1m, 2m, 0.5m);
        var second = new HistoryTradeSpec("QQQ", "2013-10-07T12:00:00Z", "2013-10-07T13:00:00Z",
            1m, 3m, 0.5m);
        Stage(host.Scratch, new HistoryRunSpec("keys-a", Curve: Two,
            Trades: new[] { first, first, second, second, second }));
        Stage(host.Scratch, new HistoryRunSpec("keys-b", Curve: Two,
            Trades: new[] { first, first, first, second, second, second }));

        var trades = Parse(await host.Client.GetStringAsync(
            "/api/history/compare?a=keys-a&b=keys-b")).Get("trades");
        // Overlap is min(2,3)+min(3,3)=5 trades across two keys, not "2" as a key count.
        Assert.AreEqual(5, trades.Get("commonTrades").GetInt32());
        Assert.AreEqual(0, trades.Get("onlyTradesInA").GetInt32());
        Assert.AreEqual(1, trades.Get("onlyTradesInB").GetInt32());
        Assert.AreEqual(1, trades.Get("differingKeys").GetInt32(),
            "SPY 2-vs-3 copies of the same detail is one differing key");
        Assert.AreEqual(1, trades.Get("differingDetails").GetInt32());
    }
}
