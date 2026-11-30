using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio;
using QuantConnect.WLStyle.Studio.OptimizerImport;

namespace QuantConnect.WLStyle.Studio.Tests.Optimizations;

/// <summary>Regression tests for the PR #15 round-2 review. Every test here fails on 262e9d4e4.</summary>
[TestFixture]
public class OptimizerFix2Tests
{
    private ScratchRoots _scratch;

    [SetUp]
    public void SetUp() => _scratch = ResultsTestSupport.NewScratch();


    private static string OptimizerJs() => File.ReadAllText(Path.GetFullPath(Path.Combine(
        ResultsTestSupport.TestsDirectory, "..", "WLStyle.Studio", "wwwroot", "optimizer", "optimizer.js")));

    private HttpClient Client { get; set; }
    private WebApplication App { get; set; }

    private async Task Start(params (string fixture, string id)[] runs)
    {
        foreach (var (fixture, id) in runs)
        {
            OptimizerFixture.Stage(_scratch, fixture, id);
        }
        var builder = StudioHost.CreateBuilder(Array.Empty<string>(), _scratch.ContentRoot);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string>
        {
            ["Studio:Bind"] = "127.0.0.1",
            ["Studio:Port"] = "0",
            ["Studio:RemoteAccessEnabled"] = "false",
            ["Studio:Roots:LeanCheckout"] = _scratch.Lean,
            ["Studio:Roots:StrategyWorkspace"] = _scratch.Strategy,
            ["Studio:Roots:Data"] = _scratch.Data,
            ["Studio:Roots:Results"] = _scratch.Results
        });
        App = StudioHost.Build(builder);
        await App.StartAsync();
        Client = new HttpClient { BaseAddress = new Uri(App.Urls.First()) };
    }

    [TearDown]
    public async Task StopHostAsync()
    {
        Client?.Dispose();
        if (App != null)
        {
            await App.StopAsync();
            await App.DisposeAsync();
        }
        Directory.Delete(_scratch.Parent, recursive: true);
    }

    [Test]
    public async Task Fix2_GetEndpointReturnsMetadataWithoutAttempts()
    {
        await Start(("synthetic", "meta-run"));
        var response = await Client.GetAsync("/api/optimizations/meta-run");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        Assert.IsFalse(root.TryGetProperty("attempts", out _), "metadata must not carry the full attempt list");
        Assert.AreEqual(6, root.GetProperty("candidateCount").GetInt32());
    }

    [Test]
    public async Task Fix2_MetadataCarriesCanonicalAxisValues()
    {
        await Start(("axis-thousands", "axis-run"));
        var response = await Client.GetAsync("/api/optimizations/axis-run");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var axisValues = json.RootElement.GetProperty("axisValues");
        Assert.AreEqual(1000m, axisValues.GetProperty("Risk").GetProperty("1,000").GetDecimal());
        Assert.AreEqual(2m, axisValues.GetProperty("Risk").GetProperty("2").GetDecimal());
    }

    [Test]
    public async Task Fix2_UnknownStatusIsNonRankingWithReason()
    {
        await Start(("unknown-status", "unknown-run"));
        var response = await Client.GetAsync("/api/optimizations/unknown-run/table");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var row = json.RootElement[0];
        Assert.IsTrue(row.GetProperty("isNonRanking").GetBoolean());
        StringAssert.Contains("unrecognized", row.GetProperty("nonRankingReason").GetString());
    }

    [Test]
    public async Task Fix2_MalformedParameterMapIsNonRankingWithReason()
    {
        await Start(("malformed-params", "params-run"));
        var response = await Client.GetAsync("/api/optimizations/params-run/table");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var row = json.RootElement[0];
        Assert.IsTrue(row.GetProperty("isNonRanking").GetBoolean());
        StringAssert.Contains("parameter", row.GetProperty("nonRankingReason").GetString());
    }

    [Test]
    public void Fix2_ImporterExposesBoundedPageReader()
    {
        var method = typeof(OptimizerImporter).GetMethod("ImportPage", BindingFlags.Public | BindingFlags.Instance);
        Assert.IsNotNull(method, "the importer must expose a page-only reader for /table");
        Assert.AreEqual("OptimizerPage", method.ReturnType.Name);
    }

    [Test]
    public void Fix2_NonRankingReasonIsRendered()
    {
        StringAssert.Contains("nonRankingReason", OptimizerJs());
    }

    [Test]
    public void Fix2_SortAndHeatMapAreExplicitlyPageOnly()
    {
        var js = OptimizerJs();
        StringAssert.Contains("this page only", js);
        StringAssert.Contains("on this page", js);
    }

    [Test]
    public void Fix2_StaleRunResponsesAreDiscarded()
    {
        var js = OptimizerJs();
        StringAssert.Contains("generation", js);
        Assert.IsTrue(js.ToLowerInvariant().Contains("stale"));
    }
}
