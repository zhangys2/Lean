using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio;
using QuantConnect.WLStyle.Studio.Api;
using QuantConnect.WLStyle.Studio.ResultImport;
using CollectionAssert = NUnit.Framework.Legacy.CollectionAssert;

namespace QuantConnect.WLStyle.Studio.Tests;

[TestFixture]
public class ResultsApiTests
{
    [Test]
    public async Task ListEndpointReturnsFixtureRunIds()
    {
        await using var host = await HostFixture.StartAsync(
            ResultsTestSupport.Populated, ResultsTestSupport.Partial, ResultsTestSupport.Malformed);
        var response = await host.Client.GetAsync("/api/results");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(JsonValueKind.Array, json.RootElement.ValueKind);
        var ids = json.RootElement.EnumerateArray()
            .Select(item => item.GetProperty("id").GetString()).ToArray();
        CollectionAssert.AreEquivalent(
            new[] { ResultsTestSupport.Populated, ResultsTestSupport.Partial, ResultsTestSupport.Malformed }, ids);
        var malformed = json.RootElement.EnumerateArray()
            .Single(item => item.GetProperty("id").GetString() == ResultsTestSupport.Malformed);
        Assert.AreEqual("unavailable", malformed.GetProperty("status").GetString());
    }

    [Test]
    public async Task GetEndpointReturnsNormalizedContractDocument()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.Populated);
        var response = await host.Client.GetAsync("/api/results/" + ResultsTestSupport.Populated);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        Assert.AreEqual(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.AreEqual(ResultsTestSupport.Populated, root.GetProperty("run").GetProperty("id").GetString());
        Assert.AreEqual("Completed", root.GetProperty("run").GetProperty("status").GetString());
        Assert.AreEqual("available", root.GetProperty("scoreCard").GetProperty("availability").GetString());
        Assert.AreEqual(-2.086462660m, root.GetProperty("scoreCard").GetProperty("netProfit").GetDecimal());
        Assert.AreEqual("unavailable", root.GetProperty("priceChart").GetProperty("availability").GetString());
        Assert.AreEqual("unavailable", root.GetProperty("optimizer").GetProperty("availability").GetString());
        Assert.AreEqual(JsonValueKind.Object, root.GetProperty("additionalStatistics").ValueKind);
    }

    [Test]
    public async Task CurveAndTradesReturnArraysWithOffsetLimitAndTotalHeader()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.Populated);
        var id = ResultsTestSupport.Populated;

        var curve = await host.Client.GetAsync($"/api/results/{id}/curve?offset=0&limit=2");
        Assert.AreEqual(HttpStatusCode.OK, curve.StatusCode);
        Assert.AreEqual("4", curve.Headers.GetValues("X-Total-Count").Single());
        Assert.AreEqual("2", curve.Headers.GetValues("X-Limit").Single());
        using var curveJson = JsonDocument.Parse(await curve.Content.ReadAsStringAsync());
        Assert.AreEqual(2, curveJson.RootElement.GetArrayLength());
        Assert.AreEqual(100000m, curveJson.RootElement[0].GetProperty("equity").GetDecimal());

        var trades = await host.Client.GetAsync($"/api/results/{id}/trades?offset=0&limit=1000");
        Assert.AreEqual(HttpStatusCode.OK, trades.StatusCode);
        Assert.AreEqual("1", trades.Headers.GetValues("X-Total-Count").Single());
        Assert.AreEqual(ResultsEndpoints.MaxLimit.ToString(), trades.Headers.GetValues("X-Limit").Single());
        using var tradesJson = JsonDocument.Parse(await trades.Content.ReadAsStringAsync());
        Assert.AreEqual(1, tradesJson.RootElement.GetArrayLength());
    }

    [Test]
    public async Task InvalidOffsetOrLimitIsRejected()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.Populated);
        var id = ResultsTestSupport.Populated;
        foreach (var query in new[] { "offset=-1", "offset=abc", "limit=0", "limit=abc" })
        {
            var response = await host.Client.GetAsync($"/api/results/{id}/trades?{query}");
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, query);
        }
    }

    [Test]
    public async Task UnavailableCurveReturnsNamed404AndTradesStillWorks()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.Partial);
        var id = ResultsTestSupport.Partial;

        var curve = await host.Client.GetAsync($"/api/results/{id}/curve");
        Assert.AreEqual(HttpStatusCode.NotFound, curve.StatusCode);
        using var error = JsonDocument.Parse(await curve.Content.ReadAsStringAsync());
        Assert.AreEqual("unavailable", error.RootElement.GetProperty("error").GetString());
        Assert.AreEqual("equityAndDrawdownCurve", error.RootElement.GetProperty("section").GetString());
        Assert.AreEqual(ResultImporter.NotPersisted, error.RootElement.GetProperty("reason").GetString());

        var trades = await host.Client.GetAsync($"/api/results/{id}/trades");
        Assert.AreEqual(HttpStatusCode.OK, trades.StatusCode);
        using var tradesJson = JsonDocument.Parse(await trades.Content.ReadAsStringAsync());
        Assert.AreEqual(1, tradesJson.RootElement.GetArrayLength());
    }

    [Test]
    public async Task UnavailableTradesReturnsNamed404WithContractSectionName()
    {
        await using var host = await HostFixture.StartAsync("no-trades");
        var response = await host.Client.GetAsync("/api/results/no-trades/trades");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("unavailable", error.RootElement.GetProperty("error").GetString());
        Assert.AreEqual("closedTrades", error.RootElement.GetProperty("section").GetString());
        Assert.AreEqual(ResultImporter.NotPersisted, error.RootElement.GetProperty("reason").GetString());
    }

    [Test]
    public async Task RealEmptyArtifactReturns200EmptyArray()
    {
        await using var host = await HostFixture.StartAsync("empty-trades", "empty-curve");
        foreach (var (id, section) in new[] { ("empty-trades", "trades"), ("empty-curve", "curve") })
        {
            var response = await host.Client.GetAsync($"/api/results/{id}/{section}");
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, section);
            Assert.AreEqual("0", response.Headers.GetValues("X-Total-Count").Single());
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.AreEqual(0, json.RootElement.GetArrayLength());
        }
    }

    [Test]
    public async Task TraversalAbsoluteAndMalformedIdsAreRejected()
    {
        await using var host = await HostFixture.StartAsync(
            ResultsTestSupport.Populated, ResultsTestSupport.Malformed);
        foreach (var id in new[] { "%2e%2e%2foutside", "..%2foutside", "%2fetc%2fpasswd", "nested%2frun" })
        {
            var response = await host.Client.GetAsync($"/api/results/{id}");
            Assert.IsTrue(response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound
                          or HttpStatusCode.BadRequest,
                $"traversal id '{id}' returned {response.StatusCode}");
        }
        var malformed = await host.Client.GetAsync("/api/results/" + ResultsTestSupport.Malformed);
        Assert.AreEqual(HttpStatusCode.BadRequest, malformed.StatusCode);
    }

    [Test]
    public async Task RepeatedApiReadsNeverModifyFixtureSources()
    {
        var source = Path.Combine(ResultsTestSupport.FixturesDirectory, "p4-scorecard");
        var before = ResultsTestSupport.HashTree(source);
        await using (var host = await HostFixture.StartAsync(ResultsTestSupport.Populated))
        {
            for (var index = 0; index < 3; index++)
            {
                var response = await host.Client.GetAsync("/api/results/" + ResultsTestSupport.Populated);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            }
        }
        Assert.AreEqual(before, ResultsTestSupport.HashTree(source));
    }

    private sealed class HostFixture : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly ScratchRoots _scratch;

        private HostFixture(WebApplication app, HttpClient client, ScratchRoots scratch)
        {
            _app = app;
            _scratch = scratch;
            Client = client;
        }

        public HttpClient Client { get; }

        public static async Task<HostFixture> StartAsync(params string[] fixtures)
        {
            var scratch = ResultsTestSupport.NewScratch(fixtures);
            var builder = StudioHost.CreateBuilder(Array.Empty<string>(), scratch.ContentRoot);
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Studio:Bind"] = "127.0.0.1",
                ["Studio:Port"] = "0",
                ["Studio:RemoteAccessEnabled"] = "false",
                ["Studio:Roots:LeanCheckout"] = scratch.Lean,
                ["Studio:Roots:StrategyWorkspace"] = scratch.Strategy,
                ["Studio:Roots:Data"] = scratch.Data,
                ["Studio:Roots:Results"] = scratch.Results
            });
            var app = StudioHost.Build(builder);
            await app.StartAsync();
            var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            return new HostFixture(app, client, scratch);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
            Directory.Delete(_scratch.Parent, recursive: true);
        }
    }
}
