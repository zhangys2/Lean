using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio;
using QuantConnect.WLStyle.Studio.Api;

namespace QuantConnect.WLStyle.Studio.Tests.Optimizations;

[TestFixture]
public class OptimizerApiTests
{
    [Test]
    public async Task ListEndpointReportsAvailableAndUnavailableOptimizerRuns()
    {
        await using var host = await HostFixture.StartAsync(
            (OptimizerFixture.Synthetic, "synthetic-run"), (null, "empty-run"));
        var response = await host.Client.GetAsync("/api/optimizations");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(JsonValueKind.Array, json.RootElement.ValueKind);
        var available = json.RootElement.EnumerateArray()
            .Single(row => row.GetProperty("id").GetString() == "synthetic-run");
        Assert.AreEqual("available", available.GetProperty("availability").GetString());
        Assert.AreEqual("Statistics.Net Profit", available.GetProperty("objectiveName").GetString());
        Assert.AreEqual(6, available.GetProperty("candidateCount").GetInt32());
        var unavailable = json.RootElement.EnumerateArray()
            .Single(row => row.GetProperty("id").GetString() == "empty-run");
        Assert.AreEqual("unavailable", unavailable.GetProperty("availability").GetString());
    }

    [Test]
    public async Task GetEndpointKeepsObjectiveUnitWarningAndSeparateWalkForward()
    {
        await using var host = await HostFixture.StartAsync((OptimizerFixture.Synthetic, "synthetic-run"));
        var response = await host.Client.GetAsync("/api/optimizations/synthetic-run");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        Assert.AreEqual("USD", root.GetProperty("objectiveUnit").GetString());
        Assert.AreEqual("provisional-pr-9", root.GetProperty("contractStatus").GetString());
        StringAssert.Contains("in-sample", root.GetProperty("nativeSelectionWarning").GetString());
        Assert.AreEqual(2, root.GetProperty("walkForwardWindows").GetArrayLength());
        Assert.AreEqual(6, root.GetProperty("attempts").GetArrayLength());
        Assert.AreEqual(2, root.GetProperty("numericAxes").GetArrayLength());
    }

    [Test]
    public async Task TableEndpointPaginatesWithTotalCountAndNeverRanksFlaggedFirst()
    {
        await using var host = await HostFixture.StartAsync((OptimizerFixture.Synthetic, "synthetic-run"));
        var response = await host.Client.GetAsync("/api/optimizations/synthetic-run/table?offset=0&limit=2");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("6", response.Headers.GetValues("X-Total-Count").Single());
        Assert.AreEqual("2", response.Headers.GetValues("X-Limit").Single());
        using var page = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(2, page.RootElement.GetArrayLength());
        Assert.IsFalse(page.RootElement[0].GetProperty("isFlagged").GetBoolean());

        var all = await host.Client.GetAsync("/api/optimizations/synthetic-run/table?limit=1000");
        Assert.AreEqual(ResultsEndpoints.MaxLimit.ToString(), all.Headers.GetValues("X-Limit").Single());
        using var full = JsonDocument.Parse(await all.Content.ReadAsStringAsync());
        var flagged = full.RootElement.EnumerateArray()
            .Select(row => row.GetProperty("isFlagged").GetBoolean()).ToArray();
        Assert.IsFalse(flagged[0]);
        Assert.IsTrue(flagged[^1]);
        Assert.AreEqual(3, full.RootElement[3].GetProperty("rank").GetInt32(),
            "producer ranks are not renumbered when flagged rows move to the bottom");
    }

    [Test]
    public async Task InvalidRangeIsRejected()
    {
        await using var host = await HostFixture.StartAsync((OptimizerFixture.Synthetic, "synthetic-run"));
        foreach (var query in new[] { "offset=-1", "offset=abc", "limit=0", "limit=abc" })
        {
            var response = await host.Client.GetAsync($"/api/optimizations/synthetic-run/table?{query}");
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, query);
        }
    }

    [Test]
    public async Task MissingOptimizerArtifactReturnsNamed404()
    {
        await using var host = await HostFixture.StartAsync((null, "empty-run"));
        foreach (var path in new[] { "/api/optimizations/empty-run", "/api/optimizations/empty-run/table" })
        {
            var response = await host.Client.GetAsync(path);
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode, path);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.AreEqual("unavailable", json.RootElement.GetProperty("error").GetString());
            Assert.AreEqual("optimizerTable", json.RootElement.GetProperty("section").GetString());
        }
    }

    [Test]
    public async Task TraversalAndOversizedIdsAreRejectedOrNotFound()
    {
        await using var host = await HostFixture.StartAsync((OptimizerFixture.Synthetic, "synthetic-run"));
        foreach (var id in new[] { "%2e%2e%2foutside", "..%2foutside", "%2fetc%2fpasswd", "nested%2frun" })
        {
            var response = await host.Client.GetAsync("/api/optimizations/" + id);
            Assert.IsTrue(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound,
                $"{id} returned {response.StatusCode}");
        }
        var longId = new string('x', ResultsEndpoints.MaxReflectedIdLength + 1);
        var longResponse = await host.Client.GetAsync("/api/optimizations/" + longId);
        Assert.AreEqual(HttpStatusCode.NotFound, longResponse.StatusCode);
        using var json = JsonDocument.Parse(await longResponse.Content.ReadAsStringAsync());
        Assert.IsFalse(json.RootElement.TryGetProperty("id", out _));
    }

    private sealed class HostFixture : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private HostFixture(WebApplication app, HttpClient client)
        {
            _app = app;
            Client = client;
        }

        public HttpClient Client { get; }

        public static async Task<HostFixture> StartAsync(params (string fixture, string id)[] runs)
        {
            var scratch = ResultsTestSupport.NewScratch();
            foreach (var (fixture, id) in runs)
            {
                if (fixture != null)
                {
                    OptimizerFixture.Stage(scratch, fixture, id);
                }
                else
                {
                    Directory.CreateDirectory(Path.Combine(scratch.Results, id));
                }
            }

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
            var app = StudioHost.Build(builder, built => built.MapOptimizationsEndpoints());
            await app.StartAsync();
            var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            return new HostFixture(app, client);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
