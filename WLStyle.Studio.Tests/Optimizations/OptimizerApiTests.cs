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
            ("real-grid", "real-grid-run"), (null, "empty-run"),
            (null, "ordinary-backtest"), (null, "summary-only"));
        File.WriteAllText(Path.Combine(host.Results, "ordinary-backtest", "backtest.json"), "{}");
        File.WriteAllText(Path.Combine(host.Results, "summary-only", "wl-walk-forward-summary.json"), "[]");

        var response = await host.Client.GetAsync("/api/optimizations");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(JsonValueKind.Array, json.RootElement.ValueKind);
        var entries = json.RootElement.EnumerateArray().ToArray();
        CollectionAssert.AreEquivalent(new[] { "real-grid-run", "summary-only" },
            entries.Select(row => row.GetProperty("id").GetString()));

        var available = entries.Single(row => row.GetProperty("id").GetString() == "real-grid-run");
        Assert.AreEqual("available", available.GetProperty("availability").GetString());
        Assert.AreEqual("Statistics.Net Profit", available.GetProperty("objectiveName").GetString());
        Assert.AreEqual(JsonValueKind.Null, available.GetProperty("candidateCount").ValueKind);

        var summaryOnly = entries.Single(row => row.GetProperty("id").GetString() == "summary-only");
        Assert.AreEqual("unavailable", summaryOnly.GetProperty("availability").GetString());
    }

    [Test]
    public async Task GetEndpointKeepsObjectiveAndRealGridRows()
    {
        await using var host = await HostFixture.StartAsync(("real-grid", "real-grid-run"));
        var response = await host.Client.GetAsync("/api/optimizations/real-grid-run");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        Assert.AreEqual("Statistics.Net Profit", root.GetProperty("objectiveName").GetString());
        Assert.AreEqual(JsonValueKind.Null, root.GetProperty("objectiveUnit").ValueKind);
        Assert.AreEqual("provisional-pr-9", root.GetProperty("contractStatus").GetString());
        Assert.AreEqual(0, root.GetProperty("walkForwardWindows").GetArrayLength());
        Assert.AreEqual(6, root.GetProperty("candidateCount").GetInt32());
        Assert.IsFalse(root.TryGetProperty("attempts", out _));
        Assert.AreEqual(3, root.GetProperty("numericAxes").GetArrayLength());
        var table = await host.Client.GetAsync("/api/optimizations/real-grid-run/table?offset=0&limit=1");
        using var page = JsonDocument.Parse(await table.Content.ReadAsStringAsync());
        var metrics = page.RootElement[0].GetProperty("metrics");
        Assert.AreEqual("0.586", metrics.GetProperty("Statistics.Sharpe Ratio").GetString());
    }

    [Test]
    public async Task TableEndpointPaginatesWithTotalCountAndNeverRanksFlaggedFirst()
    {
        await using var host = await HostFixture.StartAsync(("real-grid", "real-grid-run"));
        var response = await host.Client.GetAsync("/api/optimizations/real-grid-run/table?offset=0&limit=2");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("6", response.Headers.GetValues("X-Total-Count").Single());
        Assert.AreEqual("2", response.Headers.GetValues("X-Limit").Single());
        using var page = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(2, page.RootElement.GetArrayLength());
        Assert.IsFalse(page.RootElement[0].GetProperty("isFlagged").GetBoolean());

        var all = await host.Client.GetAsync("/api/optimizations/real-grid-run/table?limit=1000");
        Assert.AreEqual(ResultsEndpoints.MaxLimit.ToString(), all.Headers.GetValues("X-Limit").Single());
        using var full = JsonDocument.Parse(await all.Content.ReadAsStringAsync());
        var flagged = full.RootElement.EnumerateArray()
            .Select(row => row.GetProperty("isFlagged").GetBoolean()).ToArray();
        Assert.IsFalse(flagged[0]);
        Assert.IsTrue(flagged[^1]);
        Assert.AreEqual(2, full.RootElement[1].GetProperty("rank").GetInt32(),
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
        // Create the long folder so the only possible rejection is the early id policy.
        var longId = new string('x', ResultsEndpoints.MaxReflectedIdLength + 1);
        Directory.CreateDirectory(Path.Combine(host.Results, longId));
        var longResponse = await host.Client.GetAsync("/api/optimizations/" + longId);
        Assert.AreEqual(HttpStatusCode.BadRequest, longResponse.StatusCode);
        using var json = JsonDocument.Parse(await longResponse.Content.ReadAsStringAsync());
        Assert.AreEqual("Path rejected.", json.RootElement.GetProperty("error").GetString());
        Assert.IsFalse(json.RootElement.TryGetProperty("id", out _));
    }

    private sealed class HostFixture : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private HostFixture(WebApplication app, HttpClient client, string results)
        {
            _app = app;
            Client = client;
            Results = results;
        }

        public HttpClient Client { get; }
        public string Results { get; }

        public static async Task<HostFixture> StartAsync(params (string fixture, string id)[] runs)
        {
            var scratch = ResultsTestSupport.NewScratch();
            foreach (var (fixture, id) in runs)
            {
                if (fixture == "real-grid")
                {
                    OptimizerFixture.StageRealGrid(scratch, id);
                }
                else if (fixture == "real-wfo")
                {
                    OptimizerFixture.StageRealWalkForward(scratch, id);
                }
                else if (fixture != null)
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
            var app = StudioHost.Build(builder);
            await app.StartAsync();
            var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            return new HostFixture(app, client, scratch.Results);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
