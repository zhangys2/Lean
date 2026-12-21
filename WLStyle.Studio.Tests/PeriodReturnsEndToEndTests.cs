using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;
using QuantConnect.WLStyle.Studio.ResultImport;
using QuantConnect.WLStyle.Studio.Security;
using QuantConnect.WLStyle.Studio.Tests.Optimizations;
using WLStyle.Studio.Editor;
using Contract = WLStyle.Studio.Contracts;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// PRD-007 aggregate real-run verification. A real engine run (workspace template + reserved
/// wl-scorecard switch) produces storage/wl-scorecard/period-returns.json; the artifact is verified
/// for run identity, timezone/tzdb, actual starting equity and full rows; the prepublication import
/// seam sees the section before Completed; and the exact normalized API document renders identically
/// in the Workspace CDP browser and the Streamlit fake-Studio/Chromium harness at 1600px and 400px.
/// Negative checks prove loud failure on absent artifact, wrong identity and UI divergence. Aggregate
/// payload size is measured and lowered caps verified. No production code changed; loopback only.
/// </summary>
[TestFixture, NonParallelizable]
public sealed class PeriodReturnsEndToEndTests
{
    private BacktestRoots _roots;
    private string _runId;
    private string _apiJson;
    private JsonNode _artifact;
    private Contract.ReturnSeriesSection _preimportMonthly;
    private bool _preimportSawSection;
    private bool _initialImportWasUnavailable;
    private bool _lateImportSawSection;
    private string _scratchParent;

    private static string TestData => Path.Combine(ResultsTestSupport.TestsDirectory, "TestData");
    private static string AnalyticsDir => Path.Combine(BacktestTestSupport.RepoRoot, "WLStyle.Studio.Analytics");

    private static string RealDotnet()
    {
        var root = Environment.GetEnvironmentVariable("DOTNET_ROOT")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet");
        return Path.Combine(root, "dotnet");
    }

    private static string Chromium()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("PRD-007 requires Linux.");
        var candidates = new List<string>();
        var configured = Environment.GetEnvironmentVariable("CHROME_BIN");
        if (!string.IsNullOrWhiteSpace(configured)) candidates.Add(configured);
        var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "ms-playwright");
        if (Directory.Exists(cache))
            candidates.AddRange(Directory.GetDirectories(cache, "chromium-*")
                .OrderByDescending(path => path, StringComparer.Ordinal)
                .SelectMany(path => Directory.GetDirectories(path, "chrome-linux*"))
                .Select(path => Path.Combine(path, "chrome")));
        candidates.AddRange(new[] { "/usr/bin/chromium", "/usr/bin/chromium-browser", "/usr/bin/google-chrome", "/snap/bin/chromium" });
        var chromium = candidates.FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException("Chromium required: set CHROME_BIN or install Chromium.");
        if (!File.Exists(RealDotnet())) throw new FileNotFoundException("real dotnet not found", RealDotnet());
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PATH"))
            || !Environment.GetEnvironmentVariable("PATH")!.Split(Path.PathSeparator).Any(dir => File.Exists(Path.Combine(dir, "node"))))
            throw new FileNotFoundException("Node.js required on PATH for browser verification.");
        foreach (var name in new[] { "QuantConnect.Lean.Launcher.dll", "QuantConnect.Algorithm.WLStyle.dll",
                 "QuantConnect.Algorithm.CSharp.dll" })
            if (!File.Exists(Path.Combine(BacktestTestSupport.RepoRoot, "Launcher", "bin", "Release", name)))
                throw new FileNotFoundException("Release not built: missing " + name);
        if (!File.Exists(Path.Combine(BacktestTestSupport.RepoRoot, "Data", "equity", "usa", "minute", "spy", "20131007_trade.zip")))
            throw new FileNotFoundException("SPY sample data not present.");
        return chromium;
    }

    private static string ScratchParentPath =>
        Path.Combine(Environment.GetEnvironmentVariable("TMPDIR") ?? Path.GetTempPath(), "prd007-e2e");

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        Assert.IsFalse(port is 5080 or 8501, "ephemeral port must not equal a live service port");
        return port;
    }

    [OneTimeSetUp]
    public async Task DoRealEngineRun()
    {
        Chromium();
        var checkout = BacktestTestSupport.RepoRoot;
        _scratchParent = ScratchParentPath;
        Directory.CreateDirectory(_scratchParent);
        _roots = BacktestTestSupport.NewScratch("prd007-e2e") with { Lean = checkout, Data = Path.Combine(checkout, "Data") };
        var dotnet = RealDotnet();
        var host = await BacktestHostFixture.StartAsync(_roots, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Studio:Backtests:LauncherKind"] = "dotnet",
            ["Studio:Backtests:LauncherConfig"] = "Launcher/config.json",
            ["Studio:Backtests:LauncherAssembly"] = "Launcher/bin/Release/QuantConnect.Lean.Launcher.dll",
            ["Studio:Backtests:AlgorithmAssembly"] = "Launcher/bin/Release/QuantConnect.Algorithm.CSharp.dll",
            ["Studio:Backtests:WorkingDirectory"] = "Launcher/bin/Release",
            ["Studio:Backtests:DotnetPath"] = dotnet,
            ["Studio:Backtests:TimeoutSeconds"] = "300",
            ["Studio:Editor:DotnetPath"] = dotnet,
            ["Studio:Editor:BuildRoot"] = Path.Combine(_scratchParent, "build"),
            ["Studio:Editor:TimeoutSeconds"] = "300"
        });
        try
        {
            var runner = host.Services.GetRequiredService<RunCoordinator>();
            var importer = host.Services.GetRequiredService<ResultImporter>();
            runner.Gate = phase =>
            {
                var artifact = Path.Combine(_roots.Results, _runId ?? "", "storage", "wl-scorecard", "period-returns.json");
                if (phase == "preimport" && _runId != null && File.Exists(artifact))
                {
                    var bytes = File.ReadAllBytes(artifact);
                    File.Delete(artifact);
                    _initialImportWasUnavailable = importer.Import(_runId).MonthlyReturns.Availability == "unavailable";
                    File.WriteAllBytes(Path.Combine(_scratchParent, "period-returns.json"), bytes);
                }
                if (phase == "precommit" && _runId != null && !importer.IsPublishedResult(_runId))
                {
                    File.Copy(Path.Combine(_scratchParent, "period-returns.json"), artifact, overwrite: true);
                    _preimportMonthly = importer.Import(_runId).MonthlyReturns;
                    _preimportSawSection = _preimportMonthly.Periods.Count > 0;
                    _lateImportSawSection = _preimportSawSection;
                }
                return Task.CompletedTask;
            };
            File.WriteAllText(Path.Combine(_roots.Strategy, "Prd007Sma.cs"), StrategyTemplate.Create("Prd007Sma"));
            var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Prd007Sma.cs");
            var response = await WorkspaceRunApiTests.PostRun(host, "Prd007Sma.cs", hash, new BacktestSettings
            {
                Dataset = "local-lean", Symbols = new[] { "SPY" }, Sizer = "Quantity"
            });
            Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync());
            using var started = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            _runId = started.RootElement.GetProperty("id").GetString()!;
            var manifest = await BacktestTestSupport.WaitForTerminal(host, _runId, 300);
            Assert.AreEqual(RunStatus.Completed, manifest.Status, "run failed: " + manifest.FailureCode);
            var artifactPath = Path.Combine(_roots.Results, _runId, "storage", "wl-scorecard", "period-returns.json");
            Assert.IsTrue(File.Exists(artifactPath), "real producer wrote period-returns.json");
            _artifact = JsonNode.Parse(File.ReadAllText(artifactPath))!;
            _apiJson = await host.Client.GetStringAsync("/api/results/" + _runId);
        }
        finally
        {
            // Release the results-root lease so per-test hosts can acquire it.
            await host.DisposeAsync();
        }
    }

    [OneTimeTearDown]
    public void RemoveScratchParent()
    {
        if (_scratchParent != null && Directory.Exists(_scratchParent))
            Directory.Delete(_scratchParent, recursive: true);
    }

    [Test]
    public void RealArtifactCarriesIdentityTimezoneAndFullRows()
    {
        Assert.AreEqual(1, _artifact["SchemaVersion"]!.GetValue<int>());
        Assert.AreEqual("ScoreCard", _artifact["Provenance"]!.GetValue<string>());
        Assert.AreEqual(_runId, _artifact["StudioRunId"]!.GetValue<string>(), "STUDIO_RUN_ID == folder ID (DEC-015)");
        Assert.AreEqual(StrategyTemplate.Namespace + ".Prd007Sma", _artifact["AlgorithmId"]!.GetValue<string>());
        Assert.IsFalse(string.IsNullOrEmpty(_artifact["TimeZoneId"]!.GetValue<string>()));
        Assert.IsFalse(string.IsNullOrEmpty(_artifact["TzdbVersion"]!.GetValue<string>()));
        Assert.AreEqual(100000m, _artifact["StartingEquity"]!.GetValue<decimal>());
        Assert.IsNotNull(_artifact["StartingEquityTimeUtc"]);
        foreach (var series in new[] { "Monthly", "Annual" })
        {
            Assert.IsTrue(_artifact[series]!["Rows"]!.AsArray().Count > 0, $"{series} rows exist");
            Assert.AreEqual("fraction", _artifact[series]!["Unit"]!.GetValue<string>());
        }
    }

    [Test]
    public void PreimportSeesRealPeriodsBeforeCompletedAndApiMatchesArtifact()
    {
        Assert.IsTrue(_initialImportWasUnavailable, "initial import before artifact arrival is unavailable");
        Assert.IsTrue(_lateImportSawSection, "precommit re-import sees late real Periods before Completed");
        Assert.AreEqual("fraction", _preimportMonthly.Unit);
        Assert.AreEqual("ScoreCard", _preimportMonthly.Provenance);
        Assert.AreEqual(100000m, _preimportMonthly.Coverage!.StartingEquity);
        using var document = JsonDocument.Parse(_apiJson);
        foreach (var (artifactName, apiName) in new[] { ("Monthly", "monthlyReturns"), ("Annual", "annualReturns") })
        {
            var series = document.RootElement.GetProperty(apiName);
            Assert.AreEqual("fraction", series.GetProperty("unit").GetString(), apiName);
            Assert.AreEqual("ScoreCard", series.GetProperty("provenance").GetString(), apiName);
            var apiPeriods = series.GetProperty("periods");
            var artifactRows = _artifact[artifactName]!["Rows"]!.AsArray();
            Assert.AreEqual(artifactRows.Count, apiPeriods.GetArrayLength(), apiName);
            for (var i = 0; i < artifactRows.Count; i++)
            {
                Assert.AreEqual(artifactRows[i]!["PeriodStart"]!.GetValue<string>(),
                    apiPeriods[i].GetProperty("periodStart").GetString(), $"{apiName} row {i} periodStart");
                var artifactReturn = artifactRows[i]!["Return"];
                if (artifactReturn == null)
                    Assert.AreEqual(JsonValueKind.Null, apiPeriods[i].GetProperty("return").ValueKind, $"{apiName} row {i}");
                else
                    Assert.AreEqual(artifactReturn.GetValue<decimal>(),
                        apiPeriods[i].GetProperty("return").GetDecimal(), $"{apiName} row {i} return");
                Assert.AreEqual(artifactRows[i]!["Reason"]?.GetValue<string>(),
                    apiPeriods[i].GetProperty("reason").GetString(), $"{apiName} row {i} reason");
            }
        }
    }

    [Test]
    public async Task WorkspaceAndStreamlitRenderIdenticalRowsAtBothWidths()
    {
        var chromium = Chromium();
        using var api = JsonDocument.Parse(_apiJson);
        var expected = ExpectedRows(api.RootElement);
        var monthlyCount = api.RootElement.GetProperty("monthlyReturns").GetProperty("periods").GetArrayLength();
        foreach (var (ui, rows) in new[]
                 {
                     ("Workspace", await ExtractWorkspaceRows(chromium)),
                     ("Streamlit", await ExtractStreamlitRows(chromium))
                 })
        {
            Assert.AreEqual(expected.Count * 2, rows.Count, $"{ui}: rows at both widths");
            for (var w = 0; w < 2; w++)
            for (var i = 0; i < expected.Count; i++)
            {
                var (period, returnText, reason) = rows[w * expected.Count + i];
                var (ep, er, eReason) = expected[i];
                AssertDisplayedRow(ui, w, i, period, returnText, reason, (ep, er, eReason), monthlyCount);
            }
        }
    }

    [Test]
    public async Task FailedEngineRunPublishesNoCompletedLinkOrPeriodDocument()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("prd007-failed"),
            new Dictionary<string, string>
            {
                ["Studio:Backtests:LauncherAssembly"] = "fixtures/hang-launcher.py",
                ["Studio:Backtests:TimeoutSeconds"] = "2"
            });
        var response = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode);
        using var started = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var id = started.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id);
        Assert.AreEqual(RunStatus.Failed, manifest.Status);
        Assert.IsEmpty(manifest.ResultId, "failed run has no Completed result link");
        using var runs = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs"));
        Assert.AreEqual("failed", runs.RootElement.EnumerateArray()
            .Single(run => run.GetProperty("id").GetString() == id).GetProperty("status").GetString());
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Client.GetAsync("/api/results/" + id)).StatusCode,
            "failed run publishes no result document or period presentation");
    }

    [Test]
    public void OldFixtureAbsentArtifactAndWrongIdentityFailLoudly()
    {
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Populated);
        try
        {
            var importer = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths));
            var document = importer.Import(ResultsTestSupport.Populated);
            foreach (var section in new[] { document.MonthlyReturns, document.AnnualReturns })
            {
                Assert.AreEqual("unavailable", section.Availability);
                StringAssert.Contains("not recorded", section.Reason);
                Assert.IsEmpty(section.Values);
                Assert.IsEmpty(section.Periods);
            }
            var run = Path.Combine(scratch.Results, ResultsTestSupport.Populated);
            File.WriteAllText(Path.Combine(run, "manifest.json"), JsonSerializer.Serialize(
                new { strategy = BacktestTestSupport.Strategy, builtType = BacktestTestSupport.Strategy }));
            var foreign = JsonNode.Parse(ResultsImportTests.PeriodJson(ResultsTestSupport.Populated))!;
            foreign["StudioRunId"] = "some-other-run";
            File.WriteAllText(Path.Combine(run, "storage", "wl-scorecard", "period-returns.json"),
                foreign.ToJsonString());
            var mismatched = importer.Import(ResultsTestSupport.Populated);
            Assert.AreEqual(ResultImporter.NotAttributable, mismatched.MonthlyReturns.Reason);
            Assert.IsEmpty(mismatched.MonthlyReturns.Periods);
        }
        finally { Directory.Delete(scratch.Parent, recursive: true); }
        using var sample = JsonDocument.Parse(File.ReadAllText(ResultsTestSupport.SampleFixturePath));
        foreach (var name in new[] { "monthlyReturns", "annualReturns" })
            Assert.AreEqual("unavailable",
                sample.RootElement.GetProperty(name).GetProperty("availability").GetString());
    }

    [Test]
    public async Task AggregatePayloadSizeAndLoweredCapsAreExplicit()
    {
        // Project a 30-year window by replacing period rows in the real document (size only).
        var node = JsonNode.Parse(_apiJson)!.AsObject();
        var realBytes = Encoding.UTF8.GetByteCount(_apiJson);
        foreach (var (section, count, annual) in new[] { ("monthlyReturns", 360, false), ("annualReturns", 30, true) })
        {
            var periods = node[section]!["periods"]!.AsArray();
            var template = periods[0]!.DeepClone();
            periods.Clear();
            for (var i = 0; i < count; i++)
            {
                var row = template.DeepClone();
                var start = new DateTime(1995, 1, 1).AddMonths(annual ? i * 12 : i);
                row["periodStart"] = start.ToString("yyyy-MM-dd");
                row["periodEnd"] = (annual ? new DateTime(start.Year, 12, 31) : start.AddMonths(1).AddDays(-1)).ToString("yyyy-MM-dd");
                periods.Add(row);
            }
        }
        var projectedBytes = Encoding.UTF8.GetByteCount(node.ToJsonString());
        TestContext.WriteLine($"real document: {realBytes} bytes; projected 30-year (360M+30A rows): {projectedBytes} bytes");
        Assert.Greater(projectedBytes, realBytes, "more rows produce a larger document");
        Assert.Greater(projectedBytes, 100_000, "30-year window is a realistic payload");

        // Lowered Studio cap: explicit error (full coverage in ResultsImportTests).
        var scratch = ResultsTestSupport.NewScratch(ResultsTestSupport.Populated);
        try
        {
            var run = Path.Combine(scratch.Results, ResultsTestSupport.Populated);
            File.WriteAllText(Path.Combine(run, "manifest.json"), JsonSerializer.Serialize(
                new { strategy = BacktestTestSupport.Strategy, builtType = BacktestTestSupport.Strategy }));
            var realArtifact = JsonNode.Parse(_artifact.ToJsonString())!;
            realArtifact["StudioRunId"] = ResultsTestSupport.Populated;
            File.WriteAllText(Path.Combine(run, "storage", "wl-scorecard", "period-returns.json"), realArtifact.ToJsonString());
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
                { ["Studio:Results:MaxArtifactBytes"] = "1" }).Build();
            var capped = new ResultImporter(scratch.Paths, new RootedPathResolver(scratch.Paths), config)
                .Import(ResultsTestSupport.Populated);
            Assert.AreEqual("unavailable", capped.MonthlyReturns.Availability);
            StringAssert.Contains("1 byte limit", capped.MonthlyReturns.Reason);
        }
        finally { Directory.Delete(scratch.Parent, recursive: true); }

        // Lowered Streamlit cap via loopback listener serving the real document.
        var payload = Encoding.UTF8.GetBytes(_apiJson);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Assert.AreNotEqual(8501, port); Assert.AreNotEqual(5080, port);
        using var acceptTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(acceptTimeout.Token);
            var stream = client.GetStream();
            var buffer = new byte[4096];
            await stream.ReadAsync(buffer);
            var header = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {payload.Length}\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(header));
            await stream.WriteAsync(payload);
        });
        var psi = new ProcessStartInfo("python3")
        {
            WorkingDirectory = AnalyticsDir,
            ArgumentList = { "-B", "-E", "-c", """
                import analytics, sys
                analytics.MAX_RESULT_BYTES = 1024
                try: analytics.StudioClient(sys.argv[1]).get_result(sys.argv[2])
                except analytics.StudioError as e:
                    if 'exceeds' in str(e) and 'Workspace' in str(e): sys.exit(0)
                    raise
                sys.exit('not rejected')
                """, $"http://127.0.0.1:{port}", _runId }
        };
        using var process = Process.Start(psi)!;
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            await server;
            Assert.AreEqual(0, process.ExitCode, "Streamlit rejects over-cap aggregate explicitly");
        }
        finally
        {
            acceptTimeout.Cancel();
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            try { await server; } catch (OperationCanceledException) { }
        }
    }

    // ---- helpers ----

    private static void AssertDisplayedRow(string ui, int width, int rowIndex, string period, string returnText,
        string reason, (string Period, decimal? Return, string Reason) expected, int monthlyCount)
    {
        var label = ui == "Workspace" ? expected.Period
            : rowIndex >= monthlyCount ? expected.Period[..4] : expected.Period[..7];
        Assert.AreEqual(label, period, $"{ui} w{width} row {rowIndex} period");
        Assert.AreEqual(expected.Reason, reason, $"{ui} w{width} row {rowIndex} reason");
        if (expected.Return == null) Assert.AreEqual("N/A", returnText, $"{ui} w{width} row {rowIndex} N/A");
        else
        {
            var places = ui == "Workspace" ? 4 : 2;
            var expectedPercent = decimal.Round(expected.Return.Value * 100m, places, MidpointRounding.AwayFromZero);
            Assert.AreEqual(expectedPercent, decimal.Parse(returnText.TrimEnd('%'), CultureInfo.InvariantCulture),
                $"{ui} w{width} row {rowIndex} display-rounded return");
        }
    }

    [TestCase("period")]
    [TestCase("return")]
    [TestCase("reason")]
    public void UiComparisonRejectsDivergedRows(string mutation)
    {
        var expected = ("2013-10-01", (decimal?)0.01234m, "ok");
        var shown = mutation switch
        {
            "period" => ("2013", "1.23%", "ok"),
            "return" => ("2013-10", "1.24%", "ok"),
            _ => ("2013-10", "1.23%", "wrong-reason")
        };
        Assert.Throws<AssertionException>(() => AssertDisplayedRow(
            "Streamlit", 1600, 0, shown.Item1, shown.Item2, shown.Item3, expected, 1));
    }

    private static List<(string Period, decimal? Return, string Reason)> ExpectedRows(JsonElement root)
    {
        var rows = new List<(string, decimal?, string)>();
        foreach (var section in new[] { "monthlyReturns", "annualReturns" })
        foreach (var row in root.GetProperty(section).GetProperty("periods").EnumerateArray())
        {
            var ret = row.GetProperty("return");
            rows.Add((row.GetProperty("periodStart").GetString()!,
                ret.ValueKind == JsonValueKind.Null ? null : ret.GetDecimal(),
                row.GetProperty("reason").GetString() ?? ""));
        }
        return rows;
    }

    private static List<(string Period, string Return, string Reason)> ParseRows(string output)
    {
        var rows = new List<(string, string, string)>();
        foreach (var line in output.Split('\n'))
        {
            if (!line.StartsWith("ROW:")) continue;
            var parts = line.Substring(4).Split('\t');
            rows.Add((parts[0], parts[1], parts.Length > 2 ? parts[2] : ""));
        }
        Assert.IsTrue(rows.Count > 0, "no rows extracted: " + output);
        return rows;
    }

    private async Task<List<(string Period, string Return, string Reason)>> ExtractWorkspaceRows(string chromium)
    {
        // Dedicated page host (WLStyle.Studio content root for wwwroot) on the same roots.
        var port = FreePort();
        var app = J2Round2TestHost.CreateApp(_roots, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Studio:Port"] = port.ToString(CultureInfo.InvariantCulture),
            ["Studio:AllowedOrigins:0"] = $"http://127.0.0.1:{port}"
        });
        await app.StartAsync();
        var profile = Path.Combine(_scratchParent, "chrome-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(profile);
        var browser = StartChromium(chromium, profile);
        try
        {
            var activePort = Path.Combine(profile, "DevToolsActivePort");
            await BacktestTestSupport.WaitForFile(activePort, 15);
            return await RunExtract(Path.Combine(TestData, "prd007-extract.mjs"),
                File.ReadLines(activePort).First(), $"http://127.0.0.1:{port}", _runId, "workspace", "Prd007Sma");
        }
        finally
        {
            ChromiumProcessGroup.Kill(browser);
            browser.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
            try { Directory.Delete(profile, recursive: true); } catch (IOException) { }
        }
    }

    private async Task<List<(string Period, string Return, string Reason)>> ExtractStreamlitRows(string chromium)
    {
        var temp = Path.Combine(_scratchParent, "st-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var python = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".venvs", "wlstyle-analytics", "bin", "python");
        if (!File.Exists(python)) python = "python3";

        // Fake Studio: HttpListener serving the exact captured document on an ephemeral loopback port.
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{FreePort()}/");
        listener.Start();
        var studioPort = int.Parse(listener.Prefixes.First().Split(':')[2].TrimEnd('/'));
        Assert.AreNotEqual(8501, studioPort); Assert.AreNotEqual(5080, studioPort);
        var payload = Encoding.UTF8.GetBytes(_apiJson);
        var runsPayload = Encoding.UTF8.GetBytes(
            $"[{{\"resultId\":\"{_runId}\",\"status\":\"Completed\",\"strategy\":\"Prd007Sma\"}}]");
        var cts = new CancellationTokenSource();
        var server = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch (HttpListenerException) { break; }
                catch (ObjectDisposedException) { break; }
                var body = ctx.Request.Url!.AbsolutePath == "/api/runs" ? runsPayload : payload;
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = body.Length;
                await ctx.Response.OutputStream.WriteAsync(body);
                ctx.Response.Close();
            }
        });

        Process streamlit = null, browser = null;
        try
        {
            var psi = new ProcessStartInfo(python) { WorkingDirectory = AnalyticsDir, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { "-u", "-m", "streamlit", "run", Path.Combine(AnalyticsDir, "app.py"),
                     "--server.address", "127.0.0.1", "--server.port", "0", "--server.headless", "true",
                     "--browser.gatherUsageStats", "false" })
                psi.ArgumentList.Add(arg);
            psi.Environment["WLSTYLE_STUDIO_URL"] = $"http://127.0.0.1:{studioPort}";
            psi.Environment["TMPDIR"] = temp;
            psi.Environment.Remove("PYTHONPATH");
            streamlit = Process.Start(psi)!;
            var errorTask = streamlit.StandardError.ReadToEndAsync();

            // Drain all stdout while capturing the ephemeral URL.
            var appPort = 0;
            var deadline = DateTime.UtcNow.AddSeconds(60);
            var outputTask = Task.Run(async () =>
            {
                string line;
                while ((line = await streamlit.StandardOutput.ReadLineAsync()) != null)
                {
                    var m = System.Text.RegularExpressions.Regex.Match(line, @"127\.0\.0\.1:(\d+)");
                    if (m.Success) appPort = int.Parse(m.Groups[1].Value);
                }
            });
            while (DateTime.UtcNow < deadline && appPort == 0 && !streamlit.HasExited)
                await Task.Delay(200);
            if (streamlit.HasExited && appPort == 0)
                Assert.Fail("Streamlit exited early:\n" + await errorTask);
            Assert.AreNotEqual(0, appPort, "Streamlit published no port");
            Assert.AreNotEqual(8501, appPort); Assert.AreNotEqual(5080, appPort);

            var profile = Path.Combine(temp, "chrome");
            Directory.CreateDirectory(profile);
            browser = StartChromium(chromium, profile, "--headless=new");
            var activePort = Path.Combine(profile, "DevToolsActivePort");
            await BacktestTestSupport.WaitForFile(activePort, 15);
            return await RunExtract(Path.Combine(TestData, "prd007-extract.mjs"),
                File.ReadLines(activePort).First(), $"http://127.0.0.1:{appPort}", _runId, "streamlit");
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            if (browser != null) { ChromiumProcessGroup.Kill(browser); browser.Dispose(); }
            if (streamlit != null && !streamlit.HasExited)
            {
                try { streamlit.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                streamlit.Dispose();
            }
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { }
        }
    }

    private static Process StartChromium(string chromium, string profile, string headless = "--headless")
    {
        var start = new ProcessStartInfo
        {
            FileName = chromium, RedirectStandardOutput = false, RedirectStandardError = false, UseShellExecute = false
        };
        foreach (var arg in new[] { headless, "--no-sandbox", "--disable-gpu", "--disable-dev-shm-usage",
                 "--remote-debugging-address=127.0.0.1", "--remote-debugging-port=0",
                 $"--user-data-dir={profile}", "about:blank" })
            start.ArgumentList.Add(arg);
        return ChromiumProcessGroup.Start(start);
    }

    private static async Task<List<(string Period, string Return, string Reason)>> RunExtract(
        string script, string cdpPort, string baseUrl, string runId, string mode, string strategyLabel = null)
    {
        var driver = new ProcessStartInfo("node")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
        };
        driver.ArgumentList.Add(script);
        driver.ArgumentList.Add(cdpPort);
        driver.ArgumentList.Add(baseUrl);
        driver.ArgumentList.Add(runId);
        driver.ArgumentList.Add(mode);
        if (strategyLabel != null) driver.ArgumentList.Add(strategyLabel);
        using var node = Process.Start(driver)!;
        var outputTask = node.StandardOutput.ReadToEndAsync();
        var errorTask = node.StandardError.ReadToEndAsync();
        try { await node.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(180)); }
        finally { if (!node.HasExited) node.Kill(entireProcessTree: true); }
        var output = await outputTask;
        var error = await errorTask;
        Assert.AreEqual(0, node.ExitCode, $"extract failed: {error}\n{output}");
        return ParseRows(output);
    }
}
