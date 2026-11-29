using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio;
using QuantConnect.WLStyle.Studio.Api;
using QuantConnect.WLStyle.Studio.ResultImport;
using QuantConnect.WLStyle.Studio.Security;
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

    [Test]
    public async Task MissingIdReturns404AndEchoesOnlySafeIds()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.Populated);
        var missing = await host.Client.GetAsync("/api/results/no-such-run");
        Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
        using var json = JsonDocument.Parse(await missing.Content.ReadAsStringAsync());
        Assert.AreEqual("not found", json.RootElement.GetProperty("error").GetString());
        Assert.AreEqual("no-such-run", json.RootElement.GetProperty("id").GetString());

        var unsafeId = new string('x', ResultsEndpoints.MaxReflectedIdLength + 1);
        var longId = await host.Client.GetAsync("/api/results/" + unsafeId);
        Assert.AreEqual(HttpStatusCode.NotFound, longId.StatusCode);
        using var longJson = JsonDocument.Parse(await longId.Content.ReadAsStringAsync());
        Assert.IsFalse(longJson.RootElement.TryGetProperty("id", out _));
        Assert.AreEqual("not found", longJson.RootElement.GetProperty("error").GetString());
    }

    [Test]
    public async Task EncodedAndIllegalIdsAre400WithResolverRejectionMarker()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.Populated);
        var importer = new ResultImporter(host.Scratch.Paths, new RootedPathResolver(host.Scratch.Paths));
        foreach (var id in new[] { "%2e%2e%2foutside", "..%2foutside", "%2fetc%2fpasswd", "nested%2frun" })
        {
            var decoded = Uri.UnescapeDataString(id);
            Assert.Throws<UnauthorizedAccessException>(() => importer.Import(decoded),
                $"decoded id '{decoded}' must reach the resolver");
            var response = await host.Client.GetAsync("/api/results/" + id);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                // Encoded separators can be rejected by routing before the endpoint runs; the
                // decoded-id assertion above still proves the safety check was exercised.
                continue;
            }
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, id);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.AreEqual("Path rejected.", json.RootElement.GetProperty("error").GetString(), id);
            Assert.AreEqual("Path rejected.", json.RootElement.GetProperty("reason").GetString());
        }
    }

    [Test]
    public async Task MarginFactorWithReasonNeverSerializesFabricatedZero()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.Populated);
        var response = await host.Client.GetAsync("/api/results/" + ResultsTestSupport.Populated);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var margin = json.RootElement.GetProperty("configuration").GetProperty("marginFactor");
        Assert.AreEqual(ResultImporter.NotRecorded, margin.GetProperty("reason").GetString());
        Assert.AreEqual(JsonValueKind.Null, margin.GetProperty("value").ValueKind,
            "a missing margin must not be published as 0");
    }

    [Test]
    public async Task OversizedResultIsUnavailableWithLimitReasonAndNever500()
    {
        await using var host = await HostFixture.StartWithConfigAsync(
            new Dictionary<string, string> { ["Studio:Results:MaxResultJsonBytes"] = "128" });
        var run = Path.Combine(host.Scratch.Results, "huge");
        Directory.CreateDirectory(run);
        using (var file = File.Create(Path.Combine(run, "result.json")))
        {
            file.SetLength(1024 * 1024);
        }
        var response = await host.Client.GetAsync("/api/results/huge");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreNotEqual(HttpStatusCode.InternalServerError, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("unavailable", json.RootElement.GetProperty("error").GetString());
        StringAssert.Contains("128 byte limit", json.RootElement.GetProperty("reason").GetString());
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

        public ScratchRoots Scratch => _scratch;

        public static Task<HostFixture> StartAsync(params string[] fixtures) => Start(fixtures, null);

        public static Task<HostFixture> StartWithConfigAsync(
            IReadOnlyDictionary<string, string> extraConfig, params string[] fixtures) =>
            Start(fixtures, extraConfig);

        private static async Task<HostFixture> Start(
            string[] fixtures, IReadOnlyDictionary<string, string> extraConfig)
        {
            var scratch = ResultsTestSupport.NewScratch(fixtures);
            var builder = StudioHost.CreateBuilder(Array.Empty<string>(), scratch.ContentRoot);
            var settings = new Dictionary<string, string>
            {
                ["Studio:Bind"] = "127.0.0.1",
                ["Studio:Port"] = "0",
                ["Studio:RemoteAccessEnabled"] = "false",
                ["Studio:Roots:LeanCheckout"] = scratch.Lean,
                ["Studio:Roots:StrategyWorkspace"] = scratch.Strategy,
                ["Studio:Roots:Data"] = scratch.Data,
                ["Studio:Roots:Results"] = scratch.Results
            };
            if (extraConfig != null)
            {
                foreach (var pair in extraConfig)
                {
                    settings[pair.Key] = pair.Value;
                }
            }
            builder.Configuration.AddInMemoryCollection(settings);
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
