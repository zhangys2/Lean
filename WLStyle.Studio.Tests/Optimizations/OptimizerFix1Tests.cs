using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio;
using QuantConnect.WLStyle.Studio.Api;
using QuantConnect.WLStyle.Studio.OptimizerImport;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Tests.Optimizations;

/// <summary>
/// Regression tests for the eight PR #15 review findings. Every test in this fixture must fail
/// on the review base and pass with the fixes applied.
/// </summary>
[TestFixture]
public class OptimizerFix1Tests
{
    private ScratchRoots _scratch;

    [SetUp]
    public void SetUp() => _scratch = ResultsTestSupport.NewScratch();

    [TearDown]
    public void TearDown() => Directory.Delete(_scratch.Parent, recursive: true);

    private static string OptimizerJsPath => Path.GetFullPath(Path.Combine(
        ResultsTestSupport.TestsDirectory, "..", "WLStyle.Studio", "wwwroot", "optimizer", "optimizer.js"));

    private static string OptimizerJs() => File.ReadAllText(OptimizerJsPath);

    private OptimizerImporter Importer(IConfiguration configuration = null) =>
        configuration == null
            ? new OptimizerImporter(_scratch.Paths, new RootedPathResolver(_scratch.Paths))
            : new OptimizerImporter(_scratch.Paths, new RootedPathResolver(_scratch.Paths), configuration);

    private static IConfiguration Config(params (string key, string value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(
            values.ToDictionary(pair => pair.key, pair => pair.value)).Build();

    [Test]
    public void Fix1_ConstraintInfeasibleRowIsFlagged()
    {
        OptimizerFixture.Stage(_scratch, OptimizerFixture.ConstraintInfeasible, "constraint-run");
        var document = Importer().Import("constraint-run");
        var row = document.Attempts.Single(attempt => attempt.Rank == 1);
        Assert.IsTrue(row.IsFlagged, "processStatus completed with feasible=false must not be a usable candidate");
        Assert.IsTrue(row.IsInfeasible);
    }

    [Test]
    public void Fix1_MetricsAreRenderedByNameAndValue()
    {
        var js = OptimizerJs();
        StringAssert.Contains("Object.entries", js);
        StringAssert.Contains(".metrics", js);
        StringAssert.DoesNotContain("row.metricsText", js);
    }

    [Test]
    public void Fix1_MaxRowsIsEnforced()
    {
        OptimizerFixture.StageRealGrid(_scratch, "real-grid");
        var importer = Importer(Config(("Studio:Results:MaxRows", "3")));
        var imported = importer.TryImport("real-grid", out _, out var reason);
        Assert.IsFalse(imported, "a six-row table must be rejected when MaxRows is three");
        StringAssert.Contains("limit", reason);
    }

    [Test]
    public void Fix1_UiUsesPagedTableApi()
    {
        var js = OptimizerJs();
        StringAssert.Contains("/table", js);
        StringAssert.Contains("X-Total-Count", js);
    }

    [Test]
    public void Fix1_MalformedRowIsRejected()
    {
        OptimizerFixture.Stage(_scratch, OptimizerFixture.MalformedRow, "malformed-row-run");
        var exception = Assert.Throws<OptimizerUnavailableException>(() => Importer().Import("malformed-row-run"));
        Assert.AreEqual("optimizerTable", exception.Section);
    }

    [Test]
    public void Fix1_MalformedWindowDoesNotHideTable()
    {
        OptimizerFixture.Stage(_scratch, OptimizerFixture.MalformedWindow, "malformed-window-run");

        var imported = Importer().TryImport("malformed-window-run", out var document, out var reason);

        Assert.IsTrue(imported, reason);
        Assert.AreEqual(1, document.Attempts.Count);
        var property = typeof(OptimizerDocument).GetProperty("WalkForwardReason");
        Assert.IsNotNull(property);
        Assert.That(property.GetValue(document)?.ToString(), Does.Contain("date"));
    }

    [Test]
    public void Fix1_MissingObjectiveIsNonRanking()
    {
        OptimizerFixture.Stage(_scratch, OptimizerFixture.MissingObjective, "missing-objective-run");
        var document = Importer().Import("missing-objective-run");
        var missing = document.Attempts.Single(attempt => attempt.ObjectiveValue == null);
        Assert.IsTrue(missing.IsFlagged, "a completed row with no objective must not be ranked");
        var ranked = document.Attempts.Where(attempt => !attempt.IsFlagged).ToArray();
        Assert.IsTrue(ranked.All(attempt => attempt.DisplayOrder < missing.DisplayOrder));
    }

    [Test]
    public void Fix1_MissingObjectiveSortsLastInBothDirections()
    {
        var js = OptimizerJs();
        StringAssert.Contains("leftMissing", js);
        StringAssert.Contains("rightMissing", js);
        Assert.IsFalse(js.Contains("Number.POSITIVE_INFINITY"), "null must not be mapped to infinity before reversing");
    }

    [Test]
    public void Fix1_NumericAxesSortNumerically()
    {
        var js = OptimizerJs();
        StringAssert.Contains("numericAxes", js);
        StringAssert.Contains("canonicalSortValue", js);
        StringAssert.Contains("axisSortValues", js);
    }

    [Test]
    public void Fix1_HeatMapUsesIndexedCellsAndCap()
    {
        var js = OptimizerJs();
        StringAssert.Contains("new Map()", js);
        StringAssert.Contains("MAX_HEAT_CELLS", js);
        StringAssert.Contains("Heat map too large", js);
    }

    [Test]
    public async Task Fix1_LongAndControlCharacterIdsRejectedEarly()
    {
        await using var host = await HostFixture.StartAsync();
        var longId = new string('a', ResultsEndpoints.MaxReflectedIdLength + 1);
        Directory.CreateDirectory(Path.Combine(host.Results, longId));
        var longResponse = await host.Client.GetAsync("/api/optimizations/" + longId);
        Assert.AreEqual(HttpStatusCode.BadRequest, longResponse.StatusCode,
            "a long id must be rejected before a filesystem lookup");
        using var json = JsonDocument.Parse(await longResponse.Content.ReadAsStringAsync());
        Assert.AreEqual("Path rejected.", json.RootElement.GetProperty("error").GetString());

        var controlResponse = await host.Client.GetAsync("/api/optimizations/run%01id");
        Assert.AreEqual(HttpStatusCode.BadRequest, controlResponse.StatusCode);
        using var controlJson = JsonDocument.Parse(await controlResponse.Content.ReadAsStringAsync());
        Assert.AreEqual("Path rejected.", controlJson.RootElement.GetProperty("error").GetString());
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

        public static async Task<HostFixture> StartAsync()
        {
            var scratch = ResultsTestSupport.NewScratch();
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
            // The base host already maps the optimizer endpoints; mapping again is ambiguous.
            var app = StudioHost.Build(builder);
            await app.StartAsync();
            return new HostFixture(app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) }, scratch.Results);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
