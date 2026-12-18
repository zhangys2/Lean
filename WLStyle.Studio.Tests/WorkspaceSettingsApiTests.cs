using System.Net;
using System.Text.Json;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// GET/PUT /api/workspace/settings: empty settings for a missing file, revision-checked PUTs
/// (409 as for source files), unknown fields and wrong types refused, corrupt files reported and
/// never overwritten silently, the strategy id recorded in a workspace run's manifest and run
/// view, restart persistence, and a corrupt settings file never blocking the source.
/// </summary>
[TestFixture]
public class WorkspaceSettingsApiTests
{
    private const string StrategySource = "using System.Collections.Generic;\n" +
        "using QuantConnect;\n" +
        "using QuantConnect.Algorithm.WLStyle;\n" +
        "using QuantConnect.Data;\n" +
        "using QuantConnect.Orders;\n" +
        "\n" +
        "namespace WorkspaceStrategies\n" +
        "{\n" +
        "    public sealed class SettingsStrategy : WLStrategyBase\n" +
        "    {\n" +
        "        private readonly Dictionary<Symbol, TimeSeries> _fast = new();\n" +
        "        private readonly Dictionary<Symbol, TimeSeries> _slow = new();\n" +
        "\n" +
        "        public override void Initialize()\n" +
        "        {\n" +
        "            SetStartDate(2013, 10, 7);\n" +
        "            SetEndDate(2013, 10, 11);\n" +
        "            SetCash(100000);\n" +
        "            AddEquity(\"SPY\", Resolution.Minute);\n" +
        "        }\n" +
        "\n" +
        "        protected override void Initialize(BarHistory bars)\n" +
        "        {\n" +
        "            var fastPeriod = AddParameter(\"Fast\", 10, 5, 15, 1);\n" +
        "            var slowPeriod = AddParameter(\"Slow\", 30, 20, 50, 1);\n" +
        "            _fast.Add(bars.Symbol, WLSeries.SMA(bars.Close, fastPeriod));\n" +
        "            _slow.Add(bars.Symbol, WLSeries.SMA(bars.Close, slowPeriod));\n" +
        "        }\n" +
        "\n" +
        "        protected override void Execute(BarHistory bars, int idx)\n" +
        "        {\n" +
        "            if (idx == 0)\n" +
        "            {\n" +
        "                return;\n" +
        "            }\n" +
        "            if (_fast[bars.Symbol].CrossesOver(_slow[bars.Symbol], idx)\n" +
        "                && !HasOpenPosition(bars, PositionType.Long))\n" +
        "            {\n" +
        "                PlaceTrade(bars, TransactionType.Buy, OrderType.Market, 1m, signalName: \"SMA crossover\");\n" +
        "            }\n" +
        "            else if (_fast[bars.Symbol].CrossesUnder(_slow[bars.Symbol], idx)\n" +
        "                && HasOpenPosition(bars, PositionType.Long))\n" +
        "            {\n" +
        "                ClosePosition(bars, \"SMA crossunder\");\n" +
        "            }\n" +
        "        }\n" +
        "    }\n" +
        "}\n";

    private static string RealDotnet()
    {
        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet");
        return Path.Combine(dotnetRoot, "dotnet");
    }

    private static async Task<BacktestHostFixture> StartHost(BacktestRoots roots, bool realCompile)
    {
        WorkspaceRunApiTests.AddRunReferences(roots, real: realCompile);
        var dotnet = realCompile
            ? RealDotnet()
            : WorkspaceRunApiTests.WriteFakeDotnet(roots, "exit 0");
        if (realCompile && !File.Exists(dotnet))
        {
            Assert.Inconclusive("real dotnet not found: " + dotnet);
        }
        var overrides = WorkspaceRunApiTests.EditorOverrides(roots, dotnet);
        if (realCompile)
        {
            overrides["Studio:Editor:TimeoutSeconds"] = "300";
        }
        return await BacktestHostFixture.StartAsync(roots, overrides);
    }

    private static async Task<JsonDocument> GetSettings(BacktestHostFixture host, string path,
        HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await host.Client.GetAsync("/api/workspace/settings?path=" + Uri.EscapeDataString(path));
        Assert.AreEqual(expected, response.StatusCode, await response.Content.ReadAsStringAsync());
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private static Task<HttpResponseMessage> PutSettings(BacktestHostFixture host, string path, object body) =>
        host.PutAsync("/api/workspace/settings?path=" + Uri.EscapeDataString(path), body);

    [Test]
    public async Task MissingFileGivesEmptySettingsThenPutCreatesThem()
    {
        var roots = BacktestTestSupport.NewScratch("ws-settings-crud");
        File.WriteAllText(Path.Combine(roots.Strategy, "Settings.cs"), StrategySource);
        await using var host = await StartHost(roots, realCompile: false);

        using var empty = await GetSettings(host, "Settings.cs");
        Assert.AreEqual(JsonValueKind.Null, empty.RootElement.GetProperty("id").ValueKind);
        var revision = empty.RootElement.GetProperty("revision").GetString();
        Assert.AreEqual(0, empty.RootElement.GetProperty("settings").GetProperty("symbols").GetArrayLength());

        var put = await PutSettings(host, "Settings.cs", new
        {
            baseRevision = revision,
            settings = new
            {
                symbols = new[] { "SPY" },
                resolution = "Minute",
                startDate = "2013-10-07",
                endDate = "2013-10-11",
                startingCapital = 100000,
                marginFactor = 1,
                sizer = "Quantity",
                sizerAmount = 1,
                commissionPerShare = 0,
                slippagePercent = 0,
                parameters = new Dictionary<string, string> { ["Fast"] = "8" }
            }
        });
        Assert.AreEqual(HttpStatusCode.OK, put.StatusCode, await put.Content.ReadAsStringAsync());
        using var putDocument = JsonDocument.Parse(await put.Content.ReadAsStringAsync());
        var id = putDocument.RootElement.GetProperty("id").GetString();
        Assert.IsFalse(string.IsNullOrEmpty(id));
        var newRevision = putDocument.RootElement.GetProperty("revision").GetString();
        Assert.AreNotEqual(revision, newRevision);

        using var read = await GetSettings(host, "Settings.cs");
        Assert.AreEqual(id, read.RootElement.GetProperty("id").GetString());
        Assert.AreEqual(newRevision, read.RootElement.GetProperty("revision").GetString());
        var settings = read.RootElement.GetProperty("settings");
        Assert.AreEqual("SPY", settings.GetProperty("symbols")[0].GetString());
        Assert.AreEqual("8", settings.GetProperty("parameters").GetProperty("Fast").GetString());
        Assert.AreEqual(100000m, settings.GetProperty("startingCapital").GetDecimal());

        // A stale revision conflicts, as for source files, and returns the current revision.
        var stale = await PutSettings(host, "Settings.cs", new
        {
            baseRevision = revision,
            settings = new { symbols = new[] { "QQQ" } }
        });
        Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode);
        using var staleDocument = JsonDocument.Parse(await stale.Content.ReadAsStringAsync());
        Assert.AreEqual(newRevision, staleDocument.RootElement.GetProperty("revision").GetString());

        // Unknown fields are refused, at the top level and inside settings.
        var unknownTop = await PutSettings(host, "Settings.cs", new
        {
            baseRevision = newRevision,
            settings = new { },
            extra = 1
        });
        Assert.AreEqual(HttpStatusCode.BadRequest, unknownTop.StatusCode);
        var unknownInner = await PutSettings(host, "Settings.cs", new
        {
            baseRevision = newRevision,
            settings = new { symbols = new[] { "SPY" }, bogus = 1 }
        });
        Assert.AreEqual(HttpStatusCode.BadRequest, unknownInner.StatusCode,
            await unknownInner.Content.ReadAsStringAsync());

        // Wrong JSON types are refused.
        var wrongType = await PutSettings(host, "Settings.cs", new
        {
            baseRevision = newRevision,
            settings = new { symbols = "SPY" }
        });
        Assert.AreEqual(HttpStatusCode.BadRequest, wrongType.StatusCode);

        // Bad paths and missing sources are refused before any write.
        await GetSettings(host, "../escape.cs", HttpStatusCode.BadRequest);
        Assert.AreEqual(HttpStatusCode.NotFound,
            (await host.Client.GetAsync("/api/workspace/settings?path=nope.cs")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await host.Client.GetAsync("/api/workspace/settings?path=.studio/x.cs")).StatusCode);
    }

    [Test]
    public async Task CorruptFileIs422AndNeverOverwrittenSilently()
    {
        var roots = BacktestTestSupport.NewScratch("ws-settings-corrupt");
        File.WriteAllText(Path.Combine(roots.Strategy, "Settings.cs"), StrategySource);
        await using var host = await StartHost(roots, realCompile: false);
        var settingsPath = Path.Combine(roots.Strategy, ".studio", "strategies", "Settings.cs.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        File.WriteAllText(settingsPath, "not json at all");

        using var corrupt = await GetSettings(host, "Settings.cs", HttpStatusCode.UnprocessableEntity);
        Assert.AreEqual("settings-corrupt", corrupt.RootElement.GetProperty("error").GetString());
        var revision = corrupt.RootElement.GetProperty("revision").GetString();
        Assert.IsFalse(string.IsNullOrEmpty(revision));

        var refused = await PutSettings(host, "Settings.cs", new
        {
            baseRevision = "deadbeef",
            settings = new { }
        });
        Assert.AreEqual(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.AreEqual("not json at all", File.ReadAllText(settingsPath),
            "a mismatched PUT never overwrites the corrupt file");

        // Basing the PUT on the corrupt file's own revision is an explicit overwrite.
        var overwrite = await PutSettings(host, "Settings.cs", new
        {
            baseRevision = revision,
            settings = new { symbols = new[] { "SPY" } }
        });
        Assert.AreEqual(HttpStatusCode.OK, overwrite.StatusCode,
            await overwrite.Content.ReadAsStringAsync());

        // The source itself was never blocked.
        var source = await host.Client.GetAsync("/api/editor/files/Settings.cs");
        Assert.AreEqual(HttpStatusCode.OK, source.StatusCode);
    }

    [Test]
    public async Task WorkspaceRunRecordsTheStrategyIdInManifestAndView()
    {
        var roots = BacktestTestSupport.NewScratch("ws-settings-runid");
        File.WriteAllText(Path.Combine(roots.Strategy, "Settings.cs"), StrategySource);
        await using var host = await StartHost(roots, realCompile: true);
        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Settings.cs");

        var response = await WorkspaceRunApiTests.PostRun(host, "Settings.cs", hash);
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode,
            await response.Content.ReadAsStringAsync());
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var id = document.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 60);
        Assert.AreEqual(RunStatus.Completed, manifest.Status,
            "failed: " + manifest.FailureCode + " " + manifest.FailureReason);

        // The run created the settings file on first need and recorded its id.
        using var settings = await GetSettings(host, "Settings.cs");
        var strategyId = settings.RootElement.GetProperty("id").GetString();
        Assert.IsFalse(string.IsNullOrEmpty(strategyId));
        Assert.AreEqual(strategyId, manifest.StrategyId);

        using var manifestJson = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(roots.Results, id, "manifest.json")));
        Assert.AreEqual(strategyId, manifestJson.RootElement.GetProperty("strategyId").GetString());

        var view = await host.Client.GetAsync($"/api/runs/{id}");
        using var viewDocument = JsonDocument.Parse(await view.Content.ReadAsStringAsync());
        Assert.AreEqual(strategyId, viewDocument.RootElement.GetProperty("strategyId").GetString());

        // A built-in run carries no strategy id.
        var builtIn = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
        Assert.AreEqual(HttpStatusCode.Accepted, builtIn.StatusCode);
        using var builtInDocument = JsonDocument.Parse(await builtIn.Content.ReadAsStringAsync());
        var builtInId = builtInDocument.RootElement.GetProperty("id").GetString()!;
        await BacktestTestSupport.WaitForTerminal(host, builtInId, 30);
        var builtInView = await host.Client.GetAsync($"/api/runs/{builtInId}");
        using var builtInViewDocument = JsonDocument.Parse(await builtInView.Content.ReadAsStringAsync());
        Assert.AreEqual(JsonValueKind.Null,
            builtInViewDocument.RootElement.GetProperty("strategyId").ValueKind);
    }

    [Test]
    public async Task CorruptSettingsFileDoesNotBlockTheRun()
    {
        var roots = BacktestTestSupport.NewScratch("ws-settings-corrupt-run");
        File.WriteAllText(Path.Combine(roots.Strategy, "Settings.cs"), StrategySource);
        var settingsPath = Path.Combine(roots.Strategy, ".studio", "strategies", "Settings.cs.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        File.WriteAllText(settingsPath, "garbage");
        await using var host = await StartHost(roots, realCompile: true);
        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Settings.cs");

        var response = await WorkspaceRunApiTests.PostRun(host, "Settings.cs", hash);

        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode,
            await response.Content.ReadAsStringAsync());
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var id = document.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 60);
        Assert.AreEqual(RunStatus.Completed, manifest.Status);
        Assert.AreEqual(null, manifest.StrategyId,
            "a corrupt settings file is left untouched and the run carries no id");
        Assert.AreEqual("garbage", File.ReadAllText(settingsPath));
    }

    [Test]
    public async Task SettingsSurviveAHostRestart()
    {
        var roots = BacktestTestSupport.NewScratch("ws-settings-restart");
        File.WriteAllText(Path.Combine(roots.Strategy, "Settings.cs"), StrategySource);

        string id;
        string revision;
        await using (var host = await StartHost(roots, realCompile: false))
        {
            using var empty = await GetSettings(host, "Settings.cs");
            var put = await PutSettings(host, "Settings.cs", new
            {
                baseRevision = empty.RootElement.GetProperty("revision").GetString(),
                settings = new { symbols = new[] { "SPY" }, resolution = "Minute" }
            });
            Assert.AreEqual(HttpStatusCode.OK, put.StatusCode);
            using var putDocument = JsonDocument.Parse(await put.Content.ReadAsStringAsync());
            id = putDocument.RootElement.GetProperty("id").GetString()!;
            revision = putDocument.RootElement.GetProperty("revision").GetString()!;
        }

        await using (var restarted = await StartHost(roots, realCompile: false))
        {
            using var read = await GetSettings(restarted, "Settings.cs");
            Assert.AreEqual(id, read.RootElement.GetProperty("id").GetString());
            Assert.AreEqual(revision, read.RootElement.GetProperty("revision").GetString());
            Assert.AreEqual("SPY",
                read.RootElement.GetProperty("settings").GetProperty("symbols")[0].GetString());
        }
    }
}
