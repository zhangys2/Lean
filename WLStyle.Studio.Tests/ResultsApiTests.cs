using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio;
using QuantConnect.WLStyle.Studio.Api;
using QuantConnect.WLStyle.Studio.Backtests;
using QuantConnect.WLStyle.Studio.ResultImport;
using QuantConnect.WLStyle.Studio.Security;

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
        var id = ResultsTestSupport.Populated;
        var folder = Path.Combine(host.Scratch.Results, id);
        File.WriteAllText(Path.Combine(folder, "manifest.json"), JsonSerializer.Serialize(new { strategy = BacktestTestSupport.Strategy }));
        File.WriteAllText(Path.Combine(folder, "storage", "wl-scorecard", "period-returns.json"), ResultsImportTests.PeriodJson(id));
        var updated = await host.Client.GetByteArrayAsync("/api/results/" + id);
        using var current = JsonDocument.Parse(updated);
        var monthly = current.RootElement.GetProperty("monthlyReturns");
        Assert.AreEqual("fraction", monthly.GetProperty("unit").GetString());
        Assert.AreEqual("ScoreCard", monthly.GetProperty("provenance").GetString());
        Assert.AreEqual(100m, monthly.GetProperty("coverage").GetProperty("startingEquity").GetDecimal());
        Assert.AreEqual(0.1m, monthly.GetProperty("values").EnumerateArray().Single().GetProperty("return").GetDecimal());
        Assert.AreEqual("missing-current-close", monthly.GetProperty("periods")[1].GetProperty("reason").GetString());
        Assert.AreEqual(JsonValueKind.Null, monthly.GetProperty("periods")[1].GetProperty("return").ValueKind);
        Assert.AreEqual("partial", current.RootElement.GetProperty("annualReturns").GetProperty("availability").GetString());
        var section = monthly.Deserialize<global::WLStyle.Studio.Contracts.ReturnSeriesSection>(JsonSerializerOptions.Web);
        Assert.AreEqual(monthly.GetRawText(), JsonSerializer.Serialize(section, JsonSerializerOptions.Web));
    }

    [TestCase("valid"), TestCase("missing"), TestCase("malformed")]
    public async Task CoordinatorImportsPeriodsBeforePublication(string input)
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("periods"));
        var runner = host.Services.GetRequiredService<RunCoordinator>();
        var importer = host.Services.GetRequiredService<ResultImporter>();
        var imports = 0;
        global::WLStyle.Studio.Contracts.ReturnSeriesSection before = null;
        runner.Gate = phase =>
        {
            if (phase is not ("preimport" or "precommit")) return Task.CompletedTask;
            var folder = Directory.GetDirectories(host.Roots.Results, "run-*").Single();
            var id = Path.GetFileName(folder);
            if (phase == "preimport")
            {
                ResultsTestSupport.SetImporterSeam(importer, "FilesEnumeratedHook", (Action)(() => imports++));
                if (input != "missing") File.WriteAllText(Path.Combine(folder, "storage", "wl-scorecard", "period-returns.json"),
                    input == "valid" ? ResultsImportTests.PeriodJson(id) : "{");
            }
            else if (imports == 1 && !importer.IsPublishedResult(id))
                before = importer.Import(id).MonthlyReturns;
            return Task.CompletedTask;
        };
        var run = await runner.StartAsync(BacktestTestSupport.Settings());
        Assert.AreEqual(RunStatus.Completed, (await BacktestTestSupport.WaitForTerminal(host, run.Id)).Status);
        Assert.AreEqual(1, imports);
        if (input == "valid") Assert.AreEqual("partial", before.Availability);
        else StringAssert.Contains(input == "missing" ? "not recorded" : "period-returns.json", before.Reason);
    }

    [Test]
    public async Task EmbeddedPeriodsTriggerTheAggregateClientLimit()
    {
        var id = ResultsTestSupport.Populated;
        await using var host = await HostFixture.StartAsync(id);
        var limit = (await host.Client.GetByteArrayAsync("/api/results/" + id)).Length;
        var folder = Path.Combine(host.Scratch.Results, id);
        File.WriteAllText(Path.Combine(folder, "manifest.json"), JsonSerializer.Serialize(new { strategy = BacktestTestSupport.Strategy }));
        File.WriteAllText(Path.Combine(folder, "storage", "wl-scorecard", "period-returns.json"), ResultsImportTests.PeriodJson(id));
        var start = new System.Diagnostics.ProcessStartInfo("python3")
        {
            WorkingDirectory = Path.Combine(BacktestTestSupport.RepoRoot, "WLStyle.Studio.Analytics"),
            ArgumentList = { "-B", "-E", "-c", """
                import analytics, sys
                analytics.MAX_RESULT_BYTES = int(sys.argv[2])
                try: analytics.StudioClient(sys.argv[1]).get_result(sys.argv[3])
                except analytics.StudioError as error:
                    if 'exceeds' in str(error) and 'Workspace' in str(error): sys.exit(0)
                    raise
                sys.exit('aggregate response was not rejected')
                """, host.Client.BaseAddress.ToString(), limit.ToString(CultureInfo.InvariantCulture), id }
        };
        using var process = System.Diagnostics.Process.Start(start);
        await process.WaitForExitAsync();
        Assert.AreEqual(0, process.ExitCode);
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
    public async Task CurvePageWalkImportsTheResultOnce()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.Populated);
        var id = ResultsTestSupport.Populated;
        var importer = host.Services.GetRequiredService<ResultImporter>();
        var imports = 0;
        ResultsTestSupport.SetImporterSeam(importer, "FilesEnumeratedHook", (Action)(() => imports++));

        var rows = new List<JsonElement>();
        var total = -1;
        foreach (var offset in new[] { 0, 2, 4 })
        {
            var response = await host.Client.GetAsync($"/api/results/{id}/curve?offset={offset}&limit=2");
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            total = int.Parse(response.Headers.GetValues("X-Total-Count").Single(), CultureInfo.InvariantCulture);
            using var page = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            rows.AddRange(page.RootElement.EnumerateArray().Select(row => row.Clone()));
        }

        Assert.AreEqual(4, total);
        Assert.AreEqual(4, rows.Count);
        Assert.AreEqual(100000m, rows[0].GetProperty("equity").GetDecimal());
        Assert.AreEqual(-2.086462660m, rows[2].GetProperty("drawdown").GetDecimal());
        Assert.AreEqual(1, imports, "one page walk must import the result once, not once per page");
    }

    [Test]
    public async Task ChangedCurveArtifactIsReimported()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.Populated);
        var id = ResultsTestSupport.Populated;
        var importer = host.Services.GetRequiredService<ResultImporter>();
        var imports = 0;
        ResultsTestSupport.SetImporterSeam(importer, "FilesEnumeratedHook", (Action)(() => imports++));
        var artifact = Path.Combine(
            host.Scratch.Results, id, "storage", "wl-scorecard", "equity-drawdown.json");

        var before = await host.Client.GetAsync($"/api/results/{id}/curve?offset=0&limit=2");
        Assert.AreEqual(HttpStatusCode.OK, before.StatusCode);
        Assert.AreEqual("4", before.Headers.GetValues("X-Total-Count").Single());
        using (var beforeJson = JsonDocument.Parse(await before.Content.ReadAsStringAsync()))
        {
            Assert.AreEqual(100000m, beforeJson.RootElement[0].GetProperty("equity").GetDecimal());
        }
        Assert.AreEqual(1, imports);

        File.WriteAllText(artifact, """
            [
              { "Drawdown": 0.0, "DrawdownPercent": 0, "Equity": 250000.0, "TimeUtc": "2013-10-07T13:31:00Z" },
              { "Drawdown": -4.0, "DrawdownPercent": -0.004, "Equity": 249996.0, "TimeUtc": "2013-10-07T13:32:00Z" }
            ]
            """);

        var after = await host.Client.GetAsync($"/api/results/{id}/curve?offset=0&limit=2");
        Assert.AreEqual(HttpStatusCode.OK, after.StatusCode);
        Assert.AreEqual("2", after.Headers.GetValues("X-Total-Count").Single());
        using (var afterJson = JsonDocument.Parse(await after.Content.ReadAsStringAsync()))
        {
            Assert.AreEqual(250000m, afterJson.RootElement[0].GetProperty("equity").GetDecimal());
        }
        Assert.AreEqual(2, imports, "a rewritten artifact must be re-read rather than served from the cache");
    }

    [Test]
    public async Task TradesExposeExcursionsAsRecordedValuesOrNotRecorded()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.Populated, "excursions");

        var legacy = await host.Client.GetAsync($"/api/results/{ResultsTestSupport.Populated}/trades");
        Assert.AreEqual(HttpStatusCode.OK, legacy.StatusCode, "an artifact without excursions still loads");
        using var legacyJson = JsonDocument.Parse(await legacy.Content.ReadAsStringAsync());
        var legacyRow = legacyJson.RootElement[0];
        foreach (var name in new[] { "mae", "mfe", "maePercent", "mfePercent" })
        {
            Assert.AreEqual(JsonValueKind.Null, legacyRow.GetProperty(name).GetProperty("value").ValueKind, name);
            Assert.AreEqual(ResultImporter.NotRecorded,
                legacyRow.GetProperty(name).GetProperty("reason").GetString(), name);
        }

        var recorded = await host.Client.GetAsync("/api/results/excursions/trades");
        Assert.AreEqual(HttpStatusCode.OK, recorded.StatusCode);
        using var recordedJson = JsonDocument.Parse(await recorded.Content.ReadAsStringAsync());
        var row = recordedJson.RootElement[0];
        Assert.AreEqual(-1.4409m, row.GetProperty("mae").GetProperty("value").GetDecimal());
        Assert.AreEqual(0.7240m, row.GetProperty("mfe").GetProperty("value").GetDecimal());
        Assert.AreEqual(-0.9954m, row.GetProperty("maePercent").GetProperty("value").GetDecimal());
        Assert.AreEqual(0.5001m, row.GetProperty("mfePercent").GetProperty("value").GetDecimal());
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
        using var body = JsonDocument.Parse(await malformed.Content.ReadAsStringAsync());
        Assert.AreEqual("Unable to import result.", body.RootElement.GetProperty("error").GetString());
        Assert.AreEqual("import failed", body.RootElement.GetProperty("reason").GetString());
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
            var text = await response.Content.ReadAsStringAsync();
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                // A routing miss has no app-shaped body; an application 404 is this exact payload.
                using var notFound = JsonDocument.Parse(text);
                Assert.AreEqual("not found", notFound.RootElement.GetProperty("error").GetString(), id);
                continue;
            }
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, id);
            using var json = JsonDocument.Parse(text);
            var marker = json.RootElement.GetProperty("error").GetString();
            Assert.IsTrue(marker is "Path rejected." or "invalid request path",
                $"unexpected body for '{id}': {text}");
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

    // ---- A2 fix round 3 API regressions (each must fail on 11c9c58cc) ----

    [Test]
    public async Task DeepJsonIsNamedUnavailableInsteadOfBadRequest()
    {
        await using var host = await HostFixture.StartAsync();
        var run = Path.Combine(host.Scratch.Results, "deep-api");
        Directory.CreateDirectory(run);
        File.WriteAllText(Path.Combine(run, "result.json"),
            string.Concat(Enumerable.Repeat("{\"a\":", 70)) + "0" + new string('}', 70));

        var response = await host.Client.GetAsync("/api/results/deep-api");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreNotEqual(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("unavailable", json.RootElement.GetProperty("error").GetString());
        StringAssert.Contains("JSON depth limit of 64", json.RootElement.GetProperty("reason").GetString());
    }

    [Test]
    public async Task NotFoundBodiesHaveExactPropertiesOnDetailAndPagedRoutes()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.Populated);
        var longId = new string('a', ResultsEndpoints.MaxReflectedIdLength + 1);
        foreach (var (id, expectId) in new[]
                 {
                     ("no-such-run", true),
                     ("no~such", false),
                     (longId, false)
                 })
        {
            foreach (var suffix in new[] { "", "/curve", "/trades" })
            {
                var response = await host.Client.GetAsync($"/api/results/{id}{suffix}");
                Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode, id + suffix);
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var properties = json.RootElement.EnumerateObject()
                    .Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray();
                var expected = expectId
                    ? new[] { "error", "id" }
                    : new[] { "error" };
                CollectionAssert.AreEqual(expected, properties, id + suffix);
                Assert.AreEqual("not found", json.RootElement.GetProperty("error").GetString());
                Assert.IsFalse(json.RootElement.TryGetProperty("reason", out _),
                    "a 404 must never carry a reason or an exception message");
            }
        }
    }

    [Test]
    public async Task GenericIoFailureDoesNotEchoAbsolutePathsOrExceptionText()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.Populated);
        var importer = host.Services.GetRequiredService<ResultImporter>();
        var resultJson = Path.Combine(host.Scratch.Results, ResultsTestSupport.Populated, "result.json");
        ResultsTestSupport.SetImporterSeam(importer, "FilesEnumeratedHook", (Action)(() => File.Delete(resultJson)));

        var response = await host.Client.GetAsync("/api/results/" + ResultsTestSupport.Populated);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(text.Contains(host.Scratch.Parent, StringComparison.Ordinal), text);
        Assert.IsFalse(text.Contains("Could not find file", StringComparison.Ordinal), text);
        using var json = JsonDocument.Parse(text);
        Assert.AreEqual("import failed", json.RootElement.GetProperty("reason").GetString());
    }

    [Test]
    public async Task InRootRunAliasIsSkippedByApiListAndRejectedByApiDetail()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.Populated);
        Directory.CreateSymbolicLink(
            Path.Combine(host.Scratch.Results, "alias"),
            Path.Combine(host.Scratch.Results, ResultsTestSupport.Populated));

        var list = await host.Client.GetAsync("/api/results");
        using var listJson = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        var ids = listJson.RootElement.EnumerateArray()
            .Select(item => item.GetProperty("id").GetString()).ToArray();
        CollectionAssert.AreEqual(new[] { ResultsTestSupport.Populated }, ids);

        var detail = await host.Client.GetAsync("/api/results/alias");
        Assert.AreEqual(HttpStatusCode.BadRequest, detail.StatusCode);
        using var detailJson = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
        Assert.AreEqual("Path rejected.", detailJson.RootElement.GetProperty("error").GetString());
    }

    [Test]
    public async Task ResultsRootThroughDirectoryAliasWorksOverHttp()
    {
        await using var host = await HostFixture.StartWithResultsAliasAsync(ResultsTestSupport.Populated);
        var list = await host.Client.GetAsync("/api/results");
        using var listJson = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        CollectionAssert.AreEqual(new[] { ResultsTestSupport.Populated },
            listJson.RootElement.EnumerateArray().Select(item => item.GetProperty("id").GetString()).ToArray());

        var detail = await host.Client.GetAsync("/api/results/" + ResultsTestSupport.Populated);
        Assert.AreEqual(HttpStatusCode.OK, detail.StatusCode);

        var outside = Path.Combine(host.Scratch.Parent, "outside.json");
        var resultJson = Path.Combine(host.Scratch.Results, ResultsTestSupport.Populated, "result.json");
        File.Copy(resultJson, outside);
        File.Delete(resultJson);
        File.CreateSymbolicLink(resultJson, outside);
        var escaped = await host.Client.GetAsync("/api/results/" + ResultsTestSupport.Populated);
        Assert.AreEqual(HttpStatusCode.BadRequest, escaped.StatusCode);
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

        public IServiceProvider Services => _app.Services;

        public static Task<HostFixture> StartAsync(params string[] fixtures) => Start(fixtures, null, false);

        public static Task<HostFixture> StartWithConfigAsync(
            IReadOnlyDictionary<string, string> extraConfig, params string[] fixtures) =>
            Start(fixtures, extraConfig, false);

        public static Task<HostFixture> StartWithResultsAliasAsync(params string[] fixtures) =>
            Start(fixtures, null, true);

        private static async Task<HostFixture> Start(
            string[] fixtures, IReadOnlyDictionary<string, string> extraConfig, bool resultsAlias)
        {
            var scratch = ResultsTestSupport.NewScratch(fixtures);
            var results = scratch.Results;
            if (resultsAlias)
            {
                var aliasParent = Path.Combine(scratch.Parent, "alias-parent");
                Directory.CreateDirectory(aliasParent);
                results = Path.Combine(aliasParent, "results-alias");
                Directory.CreateSymbolicLink(results, scratch.Results);
            }
            var builder = StudioHost.CreateBuilder(Array.Empty<string>(), scratch.ContentRoot);
            var settings = new Dictionary<string, string>
            {
                ["Studio:Bind"] = "127.0.0.1",
                ["Studio:Port"] = "0",
                ["Studio:RemoteAccessEnabled"] = "false",
                ["Studio:Roots:LeanCheckout"] = scratch.Lean,
                ["Studio:Roots:StrategyWorkspace"] = scratch.Strategy,
                ["Studio:Roots:Data"] = scratch.Data,
                ["Studio:Roots:Results"] = results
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
