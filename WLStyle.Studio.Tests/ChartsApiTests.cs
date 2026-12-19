using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio;
using QuantConnect.WLStyle.Studio.Api;
using QuantConnect.WLStyle.Studio.ResultImport;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>P5-I chart list/detail API. Each behavior pin fails on origin/master (no routes).</summary>
[TestFixture]
public class ChartsApiTests
{
    public const string SpyKey = "SPY_R735QTJ8XC9X";

    [Test]
    public async Task ListReturnsRealArtifactStatusAndSize()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.ChartComplete);
        var response = await host.Client.GetAsync($"/api/results/{ResultsTestSupport.ChartComplete}/charts");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("available", json.RootElement.GetProperty("availability").GetString());
        var symbols = json.RootElement.GetProperty("symbols");
        Assert.AreEqual(1, symbols.GetArrayLength());
        var entry = symbols[0];
        Assert.AreEqual(SpyKey, entry.GetProperty("key").GetString());
        Assert.AreEqual("SPY", entry.GetProperty("symbol").GetString());
        Assert.AreEqual("complete", entry.GetProperty("status").GetString());
        Assert.Greater(entry.GetProperty("sizeBytes").GetInt64(), 1000);
    }

    [Test]
    public void ListStopsAtItsReadBudgetAndSaysSo()
    {
        // Listing needs summary fields only, so one request must not parse the whole folder: a run with
        // several near-cap artifacts has to come back as an explicitly partial list.
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.ChartComplete);
        try
        {
            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            var storage = Path.Combine(scratch.Results, ResultsTestSupport.ChartComplete, "storage",
                StudioChartReader.FolderName);
            var template = File.ReadAllText(Path.Combine(storage, SpyKey + ".json"));
            for (var index = 0; index < 4; index++)
            {
                File.WriteAllText(Path.Combine(storage, $"AAA{index}_R{index}.json"), template);
            }

            var artifactBytes = new FileInfo(Path.Combine(storage, SpyKey + ".json")).Length;
            var reader = new StudioChartReader(
                scratch.Paths, importer, new ResultImportOptions { MaxChartListBytes = artifactBytes });
            var list = reader.List(ResultsTestSupport.ChartComplete);

            Assert.AreEqual("available", list.Availability);
            Assert.AreEqual(1, list.Symbols.Count, "one artifact fits the budget");
            Assert.IsNotNull(list.Reason);
            StringAssert.Contains("list stopped after 1 chart files", list.Reason);
            StringAssert.Contains(artifactBytes.ToString(CultureInfo.InvariantCulture), list.Reason);

            // A budget smaller than the first artifact leaves nothing usable, which is not "available".
            var tooSmall = new StudioChartReader(
                scratch.Paths, importer, new ResultImportOptions { MaxChartListBytes = artifactBytes - 1 });
            var none = tooSmall.List(ResultsTestSupport.ChartComplete);
            Assert.AreEqual("unavailable", none.Availability);
            Assert.AreEqual(0, none.Symbols.Count);
            StringAssert.Contains("list stopped after 0 chart files", none.Reason);

            // The per-artifact cap still rejects a single oversized file rather than listing it.
            var perArtifact = new StudioChartReader(
                scratch.Paths, importer, new ResultImportOptions { MaxArtifactBytes = 16 });
            var rejected = perArtifact.List(ResultsTestSupport.ChartComplete);
            Assert.AreEqual(5, rejected.Symbols.Count, "every candidate is an entry, none is silently skipped");
            foreach (var entry in rejected.Symbols)
            {
                Assert.AreEqual("unavailable", entry.Status);
                Assert.IsNotNull(entry.Reason);
            }
            Assert.IsNull(rejected.Reason, "a rejected artifact is an entry, not a list-level budget stop");
        }
        finally
        {
            Directory.Delete(scratch.Parent, recursive: true);
        }
    }

    [Test]
    public async Task DetailReturnsStoredArtifactJson()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.ChartComplete);
        var response = await host.Client.GetAsync(
            $"/api/results/{ResultsTestSupport.ChartComplete}/charts/{SpyKey}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(1, json.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.AreEqual("complete", json.RootElement.GetProperty("status").GetString());
        Assert.Greater(json.RootElement.GetProperty("bars").GetArrayLength(), 0);
        Assert.Greater(json.RootElement.GetProperty("markers").GetArrayLength(), 0);
    }

    [Test]
    public async Task CompleteFixtureUsesDecimalStringsAndAttachment()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.ChartComplete);
        var response = await host.Client.GetAsync(
            $"/api/results/{ResultsTestSupport.ChartComplete}/charts/{SpyKey}");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var bar = json.RootElement.GetProperty("bars")[0];
        Assert.AreEqual(JsonValueKind.String, bar.GetProperty("open").ValueKind);
        Assert.AreEqual(JsonValueKind.String, bar.GetProperty("high").ValueKind);
        Assert.AreEqual(JsonValueKind.String, bar.GetProperty("low").ValueKind);
        Assert.AreEqual(JsonValueKind.String, bar.GetProperty("close").ValueKind);
        Assert.AreEqual(JsonValueKind.String, bar.GetProperty("volume").ValueKind);
        var markers = json.RootElement.GetProperty("markers");
        Assert.AreEqual("nearest", markers[0].GetProperty("attachment").GetString());
        Assert.AreEqual("no-price-data", markers[1].GetProperty("attachmentReason").GetString());
    }

    [Test]
    public async Task TruncatedArtifactKeepsStatusAndTruncations()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.ChartTruncated);
        var response = await host.Client.GetAsync(
            $"/api/results/{ResultsTestSupport.ChartTruncated}/charts/{SpyKey}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("truncated", json.RootElement.GetProperty("status").GetString());
        var truncations = json.RootElement.GetProperty("truncations");
        Assert.Greater(truncations.GetArrayLength(), 0);
        var record = truncations[0];
        Assert.AreEqual("bytes", record.GetProperty("budget").GetString());
        var budget = json.RootElement.GetProperty("budget");
        Assert.AreEqual(budget.GetProperty("maxBytes").GetInt64(), record.GetProperty("limit").GetInt64());
        Assert.LessOrEqual(record.GetProperty("kept").GetInt64(), record.GetProperty("limit").GetInt64());
    }

    [Test]
    public async Task IndicatorsFixtureServesRsiAndSmaRows()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.ChartComplete);
        var chartsDir = Path.Combine(host.Scratch.Results, ResultsTestSupport.ChartComplete,
            "storage", "wl-studio-chart");
        File.Copy(
            Path.Combine(ResultsTestSupport.FixturesDirectory, "charts", "indicators", SpyKey + ".json"),
            Path.Combine(chartsDir, SpyKey + ".json"),
            overwrite: true);
        var response = await host.Client.GetAsync(
            $"/api/results/{ResultsTestSupport.ChartComplete}/charts/{SpyKey}");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var indicators = json.RootElement.GetProperty("indicators");
        var names = new List<string>();
        foreach (var family in indicators.EnumerateArray())
        {
            names.Add(family.GetProperty("name").GetString());
            Assert.Greater(family.GetProperty("series")[0].GetProperty("values").GetArrayLength(), 0);
        }
        CollectionAssert.AreEquivalent(new[] { "SMA", "RSI" }, names);
    }

    [Test]
    public async Task ChartListCapsFileCount()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.ChartComplete);
        var chartsDir = Path.Combine(host.Scratch.Results, ResultsTestSupport.ChartComplete,
            "storage", "wl-studio-chart");
        var source = Path.Combine(chartsDir, SpyKey + ".json");
        for (var index = 0; index < 70; index++)
        {
            File.Copy(source, Path.Combine(chartsDir, $"CAP_{index:D2}.json"), overwrite: true);
        }
        var response = await host.Client.GetAsync($"/api/results/{ResultsTestSupport.ChartComplete}/charts");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(64, json.RootElement.GetProperty("symbols").GetArrayLength());
        StringAssert.Contains("64", json.RootElement.GetProperty("reason").GetString());
    }

    [Test]
    public async Task ChartListClampsSymbolText()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.ChartComplete);
        var chartsDir = Path.Combine(host.Scratch.Results, ResultsTestSupport.ChartComplete,
            "storage", "wl-studio-chart");
        var longSymbol = new string('S', StudioChartReader.MaxSymbolKeyLength * 3);
        var document = File.ReadAllText(Path.Combine(chartsDir, SpyKey + ".json"));
        File.WriteAllText(Path.Combine(chartsDir, "LONG.json"), document);
        var longPath = Path.Combine(chartsDir, "LONG.json");
        var node = JsonNode.Parse(document);
        node["keyIdentity"] = "LONG";
        node["symbol"] = longSymbol;
        node["symbolId"] = longSymbol;
        File.WriteAllText(longPath, node.ToJsonString());

        var response = await host.Client.GetAsync($"/api/results/{ResultsTestSupport.ChartComplete}/charts");
        using var list = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        string entrySymbol = null;
        foreach (var entry in list.RootElement.GetProperty("symbols").EnumerateArray())
        {
            if (entry.GetProperty("key").GetString() == "LONG")
            {
                entrySymbol = entry.GetProperty("symbol").GetString();
            }
        }
        Assert.IsNotNull(entrySymbol, "the long-symbol artifact must be listed");
        Assert.LessOrEqual(entrySymbol.Length, StudioChartReader.MaxSymbolKeyLength);
    }

    [Test]
    public async Task ChartDetailRejectsNamedPipe()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Ignore("mkfifo is only exercised on Linux.");
        }
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.ChartComplete);
        var chartsDir = Path.Combine(host.Scratch.Results, ResultsTestSupport.ChartComplete,
            "storage", "wl-studio-chart");
        var fifo = Path.Combine(chartsDir, "stalled.json");
        if (!Run("mkfifo", fifo))
        {
            Assert.Ignore("mkfifo is not available in this environment.");
        }
        var listFinished = false;
        try
        {
            var list = host.Client.GetAsync($"/api/results/{ResultsTestSupport.ChartComplete}/charts");
            var finished = await Task.WhenAny(list, Task.Delay(TimeSpan.FromSeconds(15)));
            Assert.AreSame(list, finished, "the chart list must not block on a named pipe");
            listFinished = true;
            Assert.AreEqual(HttpStatusCode.OK, (await list).StatusCode);

            var detail = host.Client.GetAsync(
                $"/api/results/{ResultsTestSupport.ChartComplete}/charts/stalled");
            var detailFinished = await Task.WhenAny(detail, Task.Delay(TimeSpan.FromSeconds(15)));
            Assert.AreSame(detail, detailFinished, "the chart detail must not block on a named pipe");
            Assert.AreEqual(HttpStatusCode.NotFound, (await detail).StatusCode);
        }
        finally
        {
            if (!listFinished)
            {
                // Unblock a reader still waiting inside open() on the base revision. Fire and forget:
                // opening a FIFO for write blocks until a reader appears, so it must not run inline.
                _ = Task.Run(() =>
                {
                    try
                    {
                        using var writer = File.Open(fifo, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                    }
                    catch (Exception)
                    {
                        // The reader may already be gone.
                    }
                });
            }
        }
    }

    [Test]
    public async Task ChartPublicationRejectsSymlinkedManifest()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.ChartComplete);
        var run = Path.Combine(host.Scratch.Results, ResultsTestSupport.ChartComplete);
        File.WriteAllText(Path.Combine(run, ".run-owned"), string.Empty);
        var escaped = Path.Combine(host.Scratch.Parent, "escaped-manifest.json");
        File.WriteAllText(escaped, "{\"status\":\"completed\"}");
        var manifest = Path.Combine(run, "manifest.json");
        File.Delete(manifest);
        File.CreateSymbolicLink(manifest, escaped);

        var response = await host.Client.GetAsync($"/api/results/{ResultsTestSupport.ChartComplete}/charts");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Test]
    public async Task ChartPublicationRejectsOversizedManifest()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.ChartComplete);
        var run = Path.Combine(host.Scratch.Results, ResultsTestSupport.ChartComplete);
        File.WriteAllText(Path.Combine(run, ".run-owned"), string.Empty);
        // Valid JSON padded past the ceiling: the base reader parses it and publishes the run.
        File.WriteAllText(Path.Combine(run, "manifest.json"),
            "{\"status\":\"completed\"}".PadRight(64 * 1024 + 4096, ' '));

        var response = await host.Client.GetAsync($"/api/results/{ResultsTestSupport.ChartComplete}/charts");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Test]
    public async Task BudgetExhaustedDetailIsNamedUnavailable()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.ChartComplete);
        var chartsDir = Path.Combine(host.Scratch.Results, ResultsTestSupport.ChartComplete,
            "storage", "wl-studio-chart");
        File.WriteAllText(Path.Combine(chartsDir, "budget-exhausted.json"),
            "{\"schemaVersion\":1,\"status\":\"budget-exhausted\",\"reason\":\"run-byte-budget\"}");

        var list = await host.Client.GetAsync($"/api/results/{ResultsTestSupport.ChartComplete}/charts");
        using var listJson = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        foreach (var entry in listJson.RootElement.GetProperty("symbols").EnumerateArray())
        {
            Assert.AreNotEqual("budget-exhausted", entry.GetProperty("key").GetString());
        }

        var detail = await host.Client.GetAsync(
            $"/api/results/{ResultsTestSupport.ChartComplete}/charts/budget-exhausted");
        Assert.AreEqual(HttpStatusCode.NotFound, detail.StatusCode);
        using var error = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
        Assert.AreEqual("unavailable", error.RootElement.GetProperty("error").GetString());
        Assert.AreEqual(StudioChartReader.NotAvailable, error.RootElement.GetProperty("reason").GetString());
    }

    [Test]
    public async Task MissingChartsFolderIsUnavailableNotAvailable()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.ChartMissing);
        var list = await host.Client.GetAsync($"/api/results/{ResultsTestSupport.ChartMissing}/charts");
        Assert.AreEqual(HttpStatusCode.OK, list.StatusCode);
        using var listJson = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        Assert.AreEqual("unavailable", listJson.RootElement.GetProperty("availability").GetString());
        Assert.AreEqual(StudioChartReader.NotAvailable, listJson.RootElement.GetProperty("reason").GetString());

        var detail = await host.Client.GetAsync(
            $"/api/results/{ResultsTestSupport.ChartMissing}/charts/{SpyKey}");
        Assert.AreEqual(HttpStatusCode.NotFound, detail.StatusCode);
        using var error = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
        Assert.AreEqual("unavailable", error.RootElement.GetProperty("error").GetString());
        Assert.AreEqual(StudioChartReader.SectionName, error.RootElement.GetProperty("section").GetString());
        Assert.AreEqual(StudioChartReader.NotAvailable, error.RootElement.GetProperty("reason").GetString());
    }

    [Test]
    public async Task OversizedChartArtifactIsUnavailableWithLimitReason()
    {
        await using var host = await HostFixture.StartWithConfigAsync(
            new Dictionary<string, string> { ["Studio:Results:MaxArtifactBytes"] = "512" },
            ResultsTestSupport.ChartComplete);
        var response = await host.Client.GetAsync(
            $"/api/results/{ResultsTestSupport.ChartComplete}/charts/{SpyKey}");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("unavailable", error.RootElement.GetProperty("error").GetString());
        StringAssert.Contains("byte limit", error.RootElement.GetProperty("reason").GetString());
    }

    [Test]
    public async Task SymlinkInChartStorageIsRejectedAsUnavailable()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.ChartComplete);
        var chartsDir = Path.Combine(host.Scratch.Results, ResultsTestSupport.ChartComplete,
            "storage", "wl-studio-chart");
        var real = Path.Combine(chartsDir, SpyKey + ".json");
        var alias = Path.Combine(chartsDir, "ALIAS_" + SpyKey + ".json");
        File.Move(real, Path.Combine(host.Scratch.Parent, "escaped-chart.json"));
        var escaped = Path.Combine(host.Scratch.Parent, "escaped-chart.json");
        File.CreateSymbolicLink(alias, escaped);
        // Direct open of the symlink name must not serve outside content.
        var response = await host.Client.GetAsync(
            $"/api/results/{ResultsTestSupport.ChartComplete}/charts/ALIAS_{SpyKey}");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("unavailable", error.RootElement.GetProperty("error").GetString());
        Assert.AreEqual(StudioChartReader.SectionName, error.RootElement.GetProperty("section").GetString());
    }

    [Test]
    public async Task BadIdAndSymbolGrammarAreRejected()
    {
        await using var host = await HostFixture.StartAsync(ResultsTestSupport.ChartComplete);
        foreach (var id in new[] { "../x", "a/b", "a\\b", new string('a', 200) })
        {
            var response = await host.Client.GetAsync($"/api/results/{Uri.EscapeDataString(id)}/charts");
            Assert.That(response.StatusCode,
                Is.EqualTo(HttpStatusCode.BadRequest).Or.EqualTo(HttpStatusCode.NotFound), id);
        }
        foreach (var symbol in new[] { "../x", "a/b", "a b", new string('z', 200) })
        {
            var response = await host.Client.GetAsync(
                $"/api/results/{ResultsTestSupport.ChartComplete}/charts/{Uri.EscapeDataString(symbol)}");
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, symbol);
        }
    }

    [Test]
    public async Task UnauthenticatedRemoteRequestIs401()
    {
        await using var host = await HostFixture.StartRemoteAsync(ResultsTestSupport.ChartComplete);
        var response = await host.Client.GetAsync($"/api/results/{ResultsTestSupport.ChartComplete}/charts");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("authentication required", error.RootElement.GetProperty("error").GetString());
    }

    [Test]
    public async Task NodeChartLayoutTestPasses()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Ignore("The Node chart harness is Linux-only.");
            return;
        }

        var testsRoot = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "WLStyle.Studio.Tests"));
        var start = new ProcessStartInfo("node")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("--test");
        start.ArgumentList.Add(Path.Combine(testsRoot, "TestData", "chart-panes.test.mjs"));
        start.ArgumentList.Add(Path.Combine(testsRoot, "TestData", "charts-curve.test.mjs"));
        start.ArgumentList.Add(Path.Combine(testsRoot, "TestData", "chart-render.test.mjs"));
        start.ArgumentList.Add(Path.Combine(testsRoot, "TestData", "chart-readout.test.mjs"));
        start.ArgumentList.Add(Path.Combine(testsRoot, "TestData", "chart-timezone.test.mjs"));
        start.ArgumentList.Add(Path.Combine(testsRoot, "TestData", "chart-link.test.mjs"));
        start.ArgumentList.Add(Path.Combine(testsRoot, "TestData", "selection.test.mjs"));
        start.ArgumentList.Add(Path.Combine(testsRoot, "TestData", "paging.test.mjs"));
        start.ArgumentList.Add(Path.Combine(testsRoot, "TestData", "inspector-model.test.mjs"));
        start.ArgumentList.Add(Path.Combine(testsRoot, "TestData", "result-cache.test.mjs"));
        start.ArgumentList.Add(Path.Combine(testsRoot, "TestData", "equity-tab.test.mjs"));
        start.ArgumentList.Add(Path.Combine(testsRoot, "TestData", "equity-tab-lifecycle.test.mjs"));

        Process process;
        try
        {
            process = Process.Start(start)
                ?? throw new AssertionException("Unable to start Node for the chart layout test.");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Assert.Inconclusive("node not found");
            return;
        }

        using var _ = process;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new AssertionException("The chart layout test exceeded its 15-second timeout.");
        }

        Assert.That(process.ExitCode, Is.Zero,
            $"Chart layout test failed. stdout: {await stdout}; stderr: {await stderr}");
    }

    /// <summary>
    /// The pure modules of the workspace page (By Symbol, Distributions, the Positions symbol
    /// filter, the metric display rounding, the Outdated comparison, the unsaved-state store)
    /// pass their node unit tests.
    /// </summary>
    [Test]
    public async Task NodeWorkspaceAndOptimizerModuleTestsPass()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Ignore("The Node module harness is Linux-only.");
            return;
        }

        var testsRoot = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "WLStyle.Studio.Tests"));
        var start = new ProcessStartInfo("node")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("--test");
        foreach (var name in new[]
                 {
                     "bysymbol.test.mjs", "distributions.test.mjs", "format-edge.test.mjs",
                     "symbolfilter.test.mjs", "symbollabel.test.mjs", "metrics-rounding.test.mjs",
                     "outdated.test.mjs", "unsaved.test.mjs"
                 })
        {
            start.ArgumentList.Add(Path.Combine(testsRoot, "TestData", name));
        }
        start.ArgumentList.Add(Path.Combine(testsRoot, "Optimizations", "optimizer.behavior.test.mjs"));

        Process process;
        try
        {
            process = Process.Start(start)
                ?? throw new AssertionException("Unable to start Node for the workspace module tests.");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Assert.Inconclusive("node not found");
            return;
        }

        using var _ = process;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new AssertionException("The workspace module tests exceeded their 15-second timeout.");
        }

        Assert.That(process.ExitCode, Is.Zero,
            $"Workspace and Optimizer module tests failed. stdout: {await stdout}; stderr: {await stderr}");
    }

    [Test]
    public void ShippedPagesLoadNoInlineScript()
    {
        // PR4: the old root shell is removed; the CSP-friendly rule now holds on every shipped
        // page — workspace (home), history and the dedicated optimizer host.
        var webRoot = Path.GetFullPath(Path.Combine(
            ResultsTestSupport.TestsDirectory, "..", "WLStyle.Studio", "wwwroot"));
        foreach (var page in new[] { "workspace/index.html", "history/index.html", "optimizer/index.html" })
        {
            var html = File.ReadAllText(Path.Combine(webRoot, page));
            // Every script must load from src= file; no inline bodies (CSP-friendly).
            var scripts = Regex.Matches(html, @"<script\b[^>]*>.*?</script>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);
            Assert.Greater(scripts.Count, 0, page);
            foreach (Match match in scripts)
            {
                StringAssert.Contains("src=", match.Value, page);
                var withoutTag = Regex.Replace(match.Value, @"^<script\b[^>]*>|</script>$", string.Empty,
                    RegexOptions.IgnoreCase);
                Assert.IsTrue(string.IsNullOrWhiteSpace(withoutTag), match.Value);
            }
        }
        var workspace = File.ReadAllText(Path.Combine(webRoot, "workspace", "index.html"));
        StringAssert.Contains("vendor/lightweight-charts/lightweight-charts.standalone.production.js", workspace);
        var notice = Path.Combine(webRoot, "vendor", "lightweight-charts", "NOTICE.md");
        var license = Path.Combine(webRoot, "vendor", "lightweight-charts", "LICENSE");
        Assert.IsTrue(File.Exists(notice), "keep lightweight-charts NOTICE");
        Assert.IsTrue(File.Exists(license), "keep lightweight-charts LICENSE");
    }

    private static bool Run(string fileName, string argument)
    {
        try
        {
            var start = new ProcessStartInfo(fileName, argument)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = Process.Start(start);
            return process != null && process.WaitForExit(5000);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private sealed class HostFixture : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly ScratchRoots _scratch;
        private readonly bool _restoreLoopback;
        private readonly bool _previousLoopback;

        private HostFixture(WebApplication app, HttpClient client, ScratchRoots scratch,
            bool restoreLoopback, bool previousLoopback)
        {
            _app = app;
            _scratch = scratch;
            Client = client;
            _restoreLoopback = restoreLoopback;
            _previousLoopback = previousLoopback;
        }

        public HttpClient Client { get; }
        public ScratchRoots Scratch => _scratch;

        public static Task<HostFixture> StartAsync(params string[] fixtures) =>
            Start(fixtures, null, remote: false);

        public static Task<HostFixture> StartWithConfigAsync(
            IReadOnlyDictionary<string, string> extraConfig, params string[] fixtures) =>
            Start(fixtures, extraConfig, remote: false);

        public static Task<HostFixture> StartRemoteAsync(params string[] fixtures) =>
            Start(fixtures, null, remote: true);

        private static async Task<HostFixture> Start(
            string[] fixtures, IReadOnlyDictionary<string, string> extraConfig, bool remote)
        {
            var scratch = ResultsTestSupport.NewScratch(fixtures);
            var previous = StudioBinding.AllowLoopbackInRemoteMode;
            if (remote)
            {
                StudioBinding.AllowLoopbackInRemoteMode = true;
            }
            try
            {
                var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                var port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
                var builder = StudioHost.CreateBuilder(Array.Empty<string>(), scratch.ContentRoot);
                var settings = new Dictionary<string, string>
                {
                    ["Studio:Bind"] = "127.0.0.1",
                    ["Studio:Port"] = port.ToString(CultureInfo.InvariantCulture),
                    ["Studio:RemoteAccessEnabled"] = remote ? "true" : "false",
                    ["Studio:RemoteBind"] = remote ? "127.0.0.1" : string.Empty,
                    ["Studio:CredentialPath"] = Path.Combine(scratch.Parent, "state", "credential"),
                    ["Studio:Roots:LeanCheckout"] = scratch.Lean,
                    ["Studio:Roots:StrategyWorkspace"] = scratch.Strategy,
                    ["Studio:Roots:Data"] = scratch.Data,
                    ["Studio:Roots:Results"] = scratch.Results,
                    ["Studio:AllowedOrigins:0"] = "http://localhost"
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
                return new HostFixture(app, client, scratch, remote, previous);
            }
            catch
            {
                if (remote)
                {
                    StudioBinding.AllowLoopbackInRemoteMode = previous;
                }
                Directory.Delete(scratch.Parent, recursive: true);
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
            if (_restoreLoopback)
            {
                StudioBinding.AllowLoopbackInRemoteMode = _previousLoopback;
            }
            Directory.Delete(_scratch.Parent, recursive: true);
        }
    }
}
