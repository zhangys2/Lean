using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;
using QuantConnect.WLStyle.Studio.Security;
using WLStyle.Studio.Editor;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// Real-compile tests for POST /api/workspace/runs: an unrelated broken file does not block a run,
/// a broken shared/ file does, the launched bytes and stored source match the compiled snapshot
/// (also after later edits), and a workspace type named like a built-in runs the workspace build
/// and is shown as such. Runs need the Release solution built; otherwise they are inconclusive.
/// </summary>
[TestFixture]
public class WorkspaceRunCompileTests
{
    private const string StrategySource = "using System.Collections.Generic;\n" +
        "using QuantConnect;\n" +
        "using QuantConnect.Algorithm.WLStyle;\n" +
        "using QuantConnect.Data;\n" +
        "using QuantConnect.Orders;\n" +
        "\n" +
        "namespace WorkspaceStrategies\n" +
        "{\n" +
        "    public sealed class GoodStrategy : WLStrategyBase\n" +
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
        "            var mark = Helper.Mark();\n" +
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

    private const string HelperSource = "namespace WorkspaceStrategies\n" +
        "{\n" +
        "    public static class Helper\n" +
        "    {\n" +
        "        public static int Mark() => 1;\n" +
        "    }\n" +
        "}\n";

    private const string BrokenSource = "namespace WorkspaceStrategies\n" +
        "{\n" +
        "    public sealed class Broken\n" +
        "    {\n" +
        "        public int Value()\n" +
        "        {\n" +
        "            return 1\n" +
        "        }\n" +
        "    }\n" +
        "}\n";

    private static string RealDotnet()
    {
        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet");
        return Path.Combine(dotnetRoot, "dotnet");
    }

    private static async Task<BacktestHostFixture> StartRealCompileHost(BacktestRoots roots)
    {
        if (!File.Exists(RealDotnet()))
        {
            Assert.Inconclusive("real dotnet not found: " + RealDotnet());
        }
        foreach (var name in new[]
                 {
                     "QuantConnect.Algorithm.WLStyle.dll", "QuantConnect.Algorithm.Framework.dll",
                     "QuantConnect.Algorithm.dll", "QuantConnect.Common.dll", "QuantConnect.Indicators.dll"
                 })
        {
            if (!File.Exists(Path.Combine(BacktestTestSupport.RepoRoot, "Launcher", "bin", "Release", name)))
            {
                Assert.Inconclusive("Release solution not built: missing " + name);
            }
        }
        WorkspaceRunApiTests.AddRunReferences(roots, real: true);
        var overrides = WorkspaceRunApiTests.EditorOverrides(roots, RealDotnet());
        overrides["Studio:Editor:TimeoutSeconds"] = "300";
        return await BacktestHostFixture.StartAsync(roots, overrides);
    }

    private static string Sha256(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string AggregateHashOf(IEnumerable<KeyValuePair<string, byte[]>> files)
    {
        var builder = new StringBuilder();
        foreach (var pair in files.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            builder.Append(pair.Key).Append('\0').Append(SourceHash.Compute(pair.Value)).Append('\n');
        }
        return SourceHash.Compute(Encoding.UTF8.GetBytes(builder.ToString()));
    }

    [Test]
    public async Task UnrelatedBrokenFileDoesNotBlockARun()
    {
        var roots = BacktestTestSupport.NewScratch("ws-real-unrelated");
        File.WriteAllText(Path.Combine(roots.Strategy, "Good.cs"), StrategySource);
        File.WriteAllText(Path.Combine(roots.Strategy, "Broken.cs"), BrokenSource);
        Directory.CreateDirectory(Path.Combine(roots.Strategy, "shared"));
        File.WriteAllText(Path.Combine(roots.Strategy, "shared", "Helper.cs"), HelperSource);
        await using var host = await StartRealCompileHost(roots);
        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Good.cs");

        var response = await WorkspaceRunApiTests.PostRun(host, "Good.cs", hash);

        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode,
            await response.Content.ReadAsStringAsync());
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var id = document.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 60);
        Assert.AreEqual(RunStatus.Completed, manifest.Status);
        Assert.IsTrue(File.Exists(Path.Combine(roots.Results, id, "build", "WLStyle.Workspace.Strategy.dll")),
            "the run snapshots the workspace build");
    }

    [Test]
    public async Task BrokenSharedFileBlocksTheRun()
    {
        var roots = BacktestTestSupport.NewScratch("ws-real-shared-broken");
        File.WriteAllText(Path.Combine(roots.Strategy, "Good.cs"), StrategySource);
        Directory.CreateDirectory(Path.Combine(roots.Strategy, "shared"));
        File.WriteAllText(Path.Combine(roots.Strategy, "shared", "Broken.cs"), BrokenSource);
        await using var host = await StartRealCompileHost(roots);
        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Good.cs");

        var response = await WorkspaceRunApiTests.PostRun(host, "Good.cs", hash);

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode,
            await response.Content.ReadAsStringAsync());
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("compile-failed", document.RootElement.GetProperty("error").GetString());
        Assert.IsTrue(document.RootElement.GetProperty("diagnostics").EnumerateArray().Any(item =>
            item.GetProperty("severity").GetString() == "error"));
        var runs = await host.Client.GetAsync("/api/runs");
        using var runsDocument = JsonDocument.Parse(await runs.Content.ReadAsStringAsync());
        Assert.AreEqual(0, runsDocument.RootElement.GetArrayLength(), "no run folder may be created");
    }

    [Test]
    public async Task LaunchedBytesAndStoredSourceMatchTheCompiledSnapshot()
    {
        var roots = BacktestTestSupport.NewScratch("ws-real-snapshot");
        var goodPath = Path.Combine(roots.Strategy, "Good.cs");
        File.WriteAllText(goodPath, StrategySource);
        Directory.CreateDirectory(Path.Combine(roots.Strategy, "shared"));
        var helperPath = Path.Combine(roots.Strategy, "shared", "Helper.cs");
        File.WriteAllText(helperPath, HelperSource);
        await using var host = await StartRealCompileHost(roots);
        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Good.cs");
        var goodBytes = File.ReadAllBytes(goodPath);
        var helperBytes = File.ReadAllBytes(helperPath);
        var expectedAggregate = AggregateHashOf(new[]
        {
            new KeyValuePair<string, byte[]>("Good.cs", goodBytes),
            new KeyValuePair<string, byte[]>("shared/Helper.cs", helperBytes)
        });

        var response = await WorkspaceRunApiTests.PostRun(host, "Good.cs", hash);
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode,
            await response.Content.ReadAsStringAsync());
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var id = document.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 60);
        Assert.AreEqual(RunStatus.Completed, manifest.Status);

        var runFolder = Path.Combine(roots.Results, id);
        var manifestJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(runFolder, "manifest.json")));
        using (manifestJson)
        {
            var record = manifestJson.RootElement.GetProperty("workspaceSource");
            Assert.AreEqual("Good.cs", record.GetProperty("workspacePath").GetString());
            Assert.AreEqual(expectedAggregate, record.GetProperty("aggregateHash").GetString());
            var fileHashes = record.GetProperty("fileHashes");
            Assert.AreEqual(Sha256(goodBytes), fileHashes.GetProperty("Good.cs").GetString());
            Assert.AreEqual(Sha256(helperBytes), fileHashes.GetProperty("shared/Helper.cs").GetString());
            Assert.AreEqual(expectedAggregate,
                manifestJson.RootElement.GetProperty("sourceRevision").GetString());
        }

        // The launched bytes are exactly the compiled snapshot.
        var launched = File.ReadAllBytes(Path.Combine(runFolder, "build", "WLStyle.Workspace.Strategy.dll"));
        using (manifestJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(runFolder, "manifest.json"))))
        {
            Assert.AreEqual("sha256:" + Sha256(launched),
                manifestJson.RootElement.GetProperty("buildDigest").GetString());
        }

        // The stored sources are the exact compiled bytes, read-only, relative paths kept.
        Assert.AreEqual(goodBytes, File.ReadAllBytes(Path.Combine(runFolder, "source", "Good.cs")));
        Assert.AreEqual(helperBytes, File.ReadAllBytes(Path.Combine(runFolder, "source", "shared", "Helper.cs")));
        foreach (var file in new[]
                 {
                     Path.Combine(runFolder, "source", "Good.cs"),
                     Path.Combine(runFolder, "source", "shared", "Helper.cs"),
                     Path.Combine(runFolder, "build", "WLStyle.Workspace.Strategy.dll")
                 })
        {
            Assert.AreEqual(0, (int)(File.GetUnixFileMode(file) & UnixFileMode.UserWrite),
                file + " must be read-only");
        }

        // The run view describes the run from its own manifest record.
        var view = await host.Client.GetAsync($"/api/runs/{id}");
        using var viewDocument = JsonDocument.Parse(await view.Content.ReadAsStringAsync());
        Assert.AreEqual("WorkspaceStrategies.GoodStrategy",
            viewDocument.RootElement.GetProperty("strategy").GetString());
        Assert.AreEqual(expectedAggregate, viewDocument.RootElement.GetProperty("sourceRevision").GetString());
        Assert.AreEqual("build/WLStyle.Workspace.Strategy.dll",
            viewDocument.RootElement.GetProperty("launchedAssembly").GetString());
        Assert.AreEqual("WLStyle.Workspace.Strategy",
            viewDocument.RootElement.GetProperty("buildAssembly").GetString());

        // GET /api/runs/{id}/source returns the recorded sources.
        var source = await host.Client.GetAsync($"/api/runs/{id}/source");
        Assert.AreEqual(HttpStatusCode.OK, source.StatusCode);
        using var sourceDocument = JsonDocument.Parse(await source.Content.ReadAsStringAsync());
        Assert.AreEqual("Good.cs", sourceDocument.RootElement.GetProperty("workspacePath").GetString());
        Assert.AreEqual(expectedAggregate, sourceDocument.RootElement.GetProperty("aggregateHash").GetString());
        var files = sourceDocument.RootElement.GetProperty("files").EnumerateArray().ToArray();
        Assert.AreEqual(2, files.Length);
        Assert.IsTrue(files.Any(file => file.GetProperty("path").GetString() == "Good.cs"
            && file.GetProperty("text").GetString()!.Contains("class GoodStrategy")));
        Assert.IsTrue(files.Any(file => file.GetProperty("path").GetString() == "shared/Helper.cs"));

        // History shows the recorded source hash instead of "unavailable".
        var history = await host.Client.GetAsync("/api/history");
        Assert.AreEqual(HttpStatusCode.OK, history.StatusCode);
        using var historyDocument = JsonDocument.Parse(await history.Content.ReadAsStringAsync());
        var row = historyDocument.RootElement.EnumerateArray()
            .First(item => item.GetProperty("id").GetString() == id);
        Assert.AreEqual(expectedAggregate, row.GetProperty("sourceHash").GetString());

        // Later edits to the workspace change neither the launched bytes nor the stored source.
        File.WriteAllText(goodPath, StrategySource + "// later edit\n");
        var sourceAfter = await host.Client.GetAsync($"/api/runs/{id}/source");
        using var afterDocument = JsonDocument.Parse(await sourceAfter.Content.ReadAsStringAsync());
        var goodAfter = afterDocument.RootElement.GetProperty("files").EnumerateArray()
            .First(file => file.GetProperty("path").GetString() == "Good.cs");
        Assert.IsFalse(goodAfter.GetProperty("text").GetString()!.Contains("later edit"),
            "the stored source is the compiled snapshot, not the live file");
        Assert.AreEqual(Sha256(launched),
            Sha256(File.ReadAllBytes(Path.Combine(runFolder, "build", "WLStyle.Workspace.Strategy.dll"))));

        // The generated Lean config points at the run's own workspace DLL, not the catalog build.
        using (var configDocument = JsonDocument.Parse(
                   File.ReadAllText(Path.Combine(runFolder, "config", "lean.json"))))
        {
            var location = configDocument.RootElement.GetProperty("algorithm-location").GetString();
            Assert.AreEqual(Path.Combine(runFolder, "build", "WLStyle.Workspace.Strategy.dll"), location);
        }

        // The run deletes through History with its read-only source/ folder in place.
        await DeleteWorkspaceRun(host, id);
        Assert.IsFalse(Directory.Exists(runFolder), "the run folder is gone after the delete");
    }

    private static async Task DeleteWorkspaceRun(BacktestHostFixture host, string id)
    {
        var issued = await host.PostAsync($"/api/history/{id}/delete-token", new { });
        Assert.AreEqual(HttpStatusCode.OK, issued.StatusCode, await issued.Content.ReadAsStringAsync());
        using var document = JsonDocument.Parse(await issued.Content.ReadAsStringAsync());
        var token = document.RootElement.GetProperty("token").GetString()!;
        var csrf = await host.CsrfAsync();
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/history/{id}");
        request.Headers.Add("Origin", "http://localhost");
        request.Headers.Add("Cookie", StudioSecurityMiddleware.CsrfCookie + "=" + csrf);
        request.Headers.Add(StudioSecurityMiddleware.CsrfHeader, csrf);
        request.Headers.Add("X-Confirm-Token", token);
        var response = await host.Client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task WorkspaceTypeNamedLikeABuiltInRunsTheWorkspaceBuild()
    {
        const string typeName = "QuantConnect.Algorithm.CSharp.WLStyle.StudioSmaCrossWLStyle";
        var roots = BacktestTestSupport.NewScratch("ws-real-collision");
        // Same fully qualified name as a built-in catalog strategy.
        File.WriteAllText(Path.Combine(roots.Strategy, "Collision.cs"), StrategySource
            .Replace("namespace WorkspaceStrategies", "namespace QuantConnect.Algorithm.CSharp.WLStyle")
            .Replace("class GoodStrategy", "class StudioSmaCrossWLStyle")
            .Replace("var mark = Helper.Mark();", ""));
        await using var host = await StartRealCompileHost(roots);

        // The built-in of the same name exists in the configured catalog build.
        var builtIn = await host.Client.GetAsync("/api/strategies/" + typeName);
        Assert.AreEqual(HttpStatusCode.OK, builtIn.StatusCode, "the name collides with a built-in");

        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Collision.cs");
        var settings = new BacktestSettings
        {
            Dataset = "local-lean",
            Symbols = new[] { "SPY" },
            Resolution = "Minute",
            StartDate = "2013-10-07",
            EndDate = "2013-10-11",
            StartingCapital = 100000m,
            MarginFactor = 1m,
            Sizer = "Quantity",
            CommissionPerShare = 0m,
            SlippagePercent = 0m
        };
        var response = await WorkspaceRunApiTests.PostRun(host, "Collision.cs", hash, settings);

        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode,
            await response.Content.ReadAsStringAsync());
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var id = document.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 60);
        Assert.AreEqual(RunStatus.Completed, manifest.Status);

        var runFolder = Path.Combine(roots.Results, id);
        var workspaceDigest = Sha256(File.ReadAllBytes(
            Path.Combine(runFolder, "build", "WLStyle.Workspace.Strategy.dll")));
        var builtInDigest = Sha256(File.ReadAllBytes(
            Path.Combine(WorkspaceRunApiTests.ScratchParent(roots), "lean", "fixtures",
                "QuantConnect.Algorithm.CSharp.dll")));
        Assert.AreNotEqual(builtInDigest, workspaceDigest, "the run launched the workspace build");

        // The run is described from its own manifest, never from the built-in of the same name.
        var view = await host.Client.GetAsync($"/api/runs/{id}");
        using var viewDocument = JsonDocument.Parse(await view.Content.ReadAsStringAsync());
        Assert.AreEqual(typeName, viewDocument.RootElement.GetProperty("strategy").GetString());
        Assert.AreEqual("WLStyle.Workspace.Strategy",
            viewDocument.RootElement.GetProperty("buildAssembly").GetString());
        Assert.AreEqual("build/WLStyle.Workspace.Strategy.dll",
            viewDocument.RootElement.GetProperty("launchedAssembly").GetString());
        Assert.AreEqual("sha256:" + workspaceDigest,
            viewDocument.RootElement.GetProperty("buildDigest").GetString());
        Assert.AreNotEqual("unavailable", viewDocument.RootElement.GetProperty("sourceRevision").GetString(),
            "a workspace run shows its recorded source hash");

        var source = await host.Client.GetAsync($"/api/runs/{id}/source");
        Assert.AreEqual(HttpStatusCode.OK, source.StatusCode);
        using var sourceDocument = JsonDocument.Parse(await source.Content.ReadAsStringAsync());
        Assert.IsTrue(sourceDocument.RootElement.GetProperty("files").EnumerateArray().Any(file =>
            file.GetProperty("text").GetString()!.Contains("class StudioSmaCrossWLStyle")));
    }

    [Test]
    public async Task WorkspaceTypeNamedLikeABuiltInRunsWithItsOwnSettings()
    {
        const string typeName = "QuantConnect.Algorithm.CSharp.WLStyle.StudioSmaCrossWLStyle";
        var roots = BacktestTestSupport.NewScratch("ws-real-own-settings");
        // Same fully qualified name as a built-in, but the workspace build declares only wl-symbols.
        File.WriteAllText(Path.Combine(roots.Strategy, "Collision.cs"), StrategySource
            .Replace("namespace WorkspaceStrategies", "namespace QuantConnect.Algorithm.CSharp.WLStyle")
            .Replace("class GoodStrategy", "class StudioSmaCrossWLStyle")
            .Replace("var mark = Helper.Mark();", "")
            .Replace("public sealed class StudioSmaCrossWLStyle",
                "[WLStudioCapabilities(1, \"wl-symbols\")]\n    public sealed class StudioSmaCrossWLStyle"));
        await using var host = await StartRealCompileHost(roots);

        // Dates outside the built-in's published window, another symbol and resolution; the local
        // data check still applies (daily QQQ data covers this range).
        var settings = new BacktestSettings
        {
            Dataset = "local-lean",
            Symbols = new[] { "QQQ" },
            Resolution = "Daily",
            StartDate = "2020-01-02",
            EndDate = "2020-06-01",
            StartingCapital = 100000m,
            MarginFactor = 1m,
            Sizer = "Quantity",
            CommissionPerShare = 0m,
            SlippagePercent = 0m
        };
        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Collision.cs");
        var response = await WorkspaceRunApiTests.PostRun(host, "Collision.cs", hash, settings);

        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode,
            await response.Content.ReadAsStringAsync());
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var id = document.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 60);
        Assert.AreEqual(RunStatus.Completed, manifest.Status);

        var view = await host.Client.GetAsync($"/api/runs/{id}");
        using var viewDocument = JsonDocument.Parse(await view.Content.ReadAsStringAsync());
        Assert.AreEqual(typeName, viewDocument.RootElement.GetProperty("strategy").GetString());
        var passed = viewDocument.RootElement.GetProperty("passedParameters");
        Assert.AreEqual("QQQ", passed.GetProperty("wl-symbols").GetString(),
            "wl-symbols is shown for a workspace run");
        Assert.AreEqual("2020-01-02", passed.GetProperty("wl-start").GetString());

        // The built-in of the same name is still refused for the same settings.
        var refused = await host.PostAsync("/api/backtests", new BacktestSettings
        {
            Strategy = typeName,
            Dataset = "local-lean",
            Symbols = new[] { "QQQ" },
            Resolution = "Daily",
            StartDate = "2020-01-02",
            EndDate = "2020-06-01",
            StartingCapital = 100000m,
            MarginFactor = 1m,
            Sizer = "Quantity",
            CommissionPerShare = 0m,
            SlippagePercent = 0m
        });
        Assert.AreEqual(HttpStatusCode.BadRequest, refused.StatusCode,
            "the built-in keeps its pinned window, universe and resolution");
    }

    [Test]
    public async Task StrategyOnlyInSharedIsRefused()
    {
        var roots = BacktestTestSupport.NewScratch("ws-real-shared-only");
        File.WriteAllText(Path.Combine(roots.Strategy, "Good.cs"),
            "namespace WorkspaceStrategies;\npublic static class SelectedFileOnly\n{\n    public static int Mark() => 1;\n}\n");
        Directory.CreateDirectory(Path.Combine(roots.Strategy, "shared"));
        File.WriteAllText(Path.Combine(roots.Strategy, "shared", "Strategy.cs"), StrategySource
            .Replace("class GoodStrategy", "class SharedStrategy")
            .Replace("var mark = Helper.Mark();", ""));
        await using var host = await StartRealCompileHost(roots);
        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Good.cs");

        var response = await WorkspaceRunApiTests.PostRun(host, "Good.cs", hash);

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode,
            await response.Content.ReadAsStringAsync());
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("compile-failed", document.RootElement.GetProperty("error").GetString());
        Assert.IsTrue(document.RootElement.GetProperty("diagnostics").EnumerateArray().Any(item =>
            item.GetProperty("code").GetString() == "STUDIO008"),
            "the one strategy is not declared in the selected file");
        var runs = await host.Client.GetAsync("/api/runs");
        using var runsDocument = JsonDocument.Parse(await runs.Content.ReadAsStringAsync());
        Assert.AreEqual(0, runsDocument.RootElement.GetArrayLength(), "no run folder may be created");
    }

    [Test]
    public async Task EmptyBodyStrategyInheritingASharedBaseRuns()
    {
        var roots = BacktestTestSupport.NewScratch("ws-real-empty-body");
        File.WriteAllText(Path.Combine(roots.Strategy, "Empty.cs"),
            "namespace WorkspaceStrategies;\npublic sealed class EmptyStrategy : SharedBase\n{\n}\n");
        Directory.CreateDirectory(Path.Combine(roots.Strategy, "shared"));
        File.WriteAllText(Path.Combine(roots.Strategy, "shared", "Base.cs"),
            "using QuantConnect;\nusing QuantConnect.Algorithm.WLStyle;\n" +
            "namespace WorkspaceStrategies\n{\n" +
            "    public abstract class SharedBase : WLStrategyBase\n    {\n" +
            "        public override void Initialize()\n        {\n" +
            "            SetStartDate(2013, 10, 7);\n            SetEndDate(2013, 10, 11);\n" +
            "            SetCash(100000);\n            AddEquity(\"SPY\", Resolution.Minute);\n        }\n" +
            "        protected override void Initialize(BarHistory bars) { }\n" +
            "        protected override void Execute(BarHistory bars, int idx) { }\n    }\n}\n");
        await using var host = await StartRealCompileHost(roots);
        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Empty.cs");

        var response = await WorkspaceRunApiTests.PostRun(host, "Empty.cs", hash);

        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode,
            await response.Content.ReadAsStringAsync());
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var id = document.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 60);
        Assert.AreEqual(RunStatus.Completed, manifest.Status);
        var view = await host.Client.GetAsync($"/api/runs/{id}");
        using var viewDocument = JsonDocument.Parse(await view.Content.ReadAsStringAsync());
        Assert.AreEqual("WorkspaceStrategies.EmptyStrategy",
            viewDocument.RootElement.GetProperty("strategy").GetString());
    }

    [Test]
    public async Task PartialStrategyWithAnEmptyPartInTheSelectedFileRuns()
    {
        var roots = BacktestTestSupport.NewScratch("ws-real-partial");
        // The selected file holds the empty part (no sequence points); shared/ holds the methods.
        File.WriteAllText(Path.Combine(roots.Strategy, "Partial.cs"),
            "using QuantConnect.Algorithm.WLStyle;\nnamespace WorkspaceStrategies\n{\n" +
            "    public sealed partial class PartialStrategy : WLStrategyBase\n    {\n    }\n}\n");
        Directory.CreateDirectory(Path.Combine(roots.Strategy, "shared"));
        File.WriteAllText(Path.Combine(roots.Strategy, "shared", "PartialMethod.cs"),
            "using QuantConnect;\nusing QuantConnect.Algorithm.WLStyle;\n" +
            "namespace WorkspaceStrategies\n{\n" +
            "    public sealed partial class PartialStrategy\n    {\n" +
            "        public override void Initialize()\n        {\n" +
            "            SetStartDate(2013, 10, 7);\n            SetEndDate(2013, 10, 11);\n" +
            "            SetCash(100000);\n            AddEquity(\"SPY\", Resolution.Minute);\n        }\n" +
            "        protected override void Initialize(BarHistory bars) { }\n" +
            "        protected override void Execute(BarHistory bars, int idx) { }\n    }\n}\n");
        await using var host = await StartRealCompileHost(roots);
        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Partial.cs");

        var response = await WorkspaceRunApiTests.PostRun(host, "Partial.cs", hash);

        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode,
            await response.Content.ReadAsStringAsync());
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var id = document.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 60);
        Assert.AreEqual(RunStatus.Completed, manifest.Status);
    }

    [Test]
    public async Task PartialStrategyWhoseSelectedPartOnlyHasANestedTypeWithAMethodRuns()
    {
        var roots = BacktestTestSupport.NewScratch("ws-real-partial-nested");
        // The selected file's only contribution is a nested type with a method: its sequence
        // points are stored under the nested type, and Roslyn's TypeDefinitionDocuments blob
        // omits the file for the outer type because the nested method covers it. The nested
        // type's documents must still count for the enclosing strategy, or the run is refused.
        File.WriteAllText(Path.Combine(roots.Strategy, "Partial.cs"),
            "using QuantConnect.Algorithm.WLStyle;\nnamespace WorkspaceStrategies\n{\n" +
            "    public sealed partial class PartialStrategy : WLStrategyBase\n    {\n" +
            "        private sealed class Marker\n        {\n" +
            "            public int Value() => 1;\n        }\n    }\n}\n");
        Directory.CreateDirectory(Path.Combine(roots.Strategy, "shared"));
        File.WriteAllText(Path.Combine(roots.Strategy, "shared", "PartialMethod.cs"),
            "using QuantConnect;\nusing QuantConnect.Algorithm.WLStyle;\n" +
            "namespace WorkspaceStrategies\n{\n" +
            "    public sealed partial class PartialStrategy\n    {\n" +
            "        public override void Initialize()\n        {\n" +
            "            SetStartDate(2013, 10, 7);\n            SetEndDate(2013, 10, 11);\n" +
            "            SetCash(100000);\n            AddEquity(\"SPY\", Resolution.Minute);\n        }\n" +
            "        protected override void Initialize(BarHistory bars) { }\n" +
            "        protected override void Execute(BarHistory bars, int idx) { }\n    }\n}\n");
        await using var host = await StartRealCompileHost(roots);
        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Partial.cs");

        var response = await WorkspaceRunApiTests.PostRun(host, "Partial.cs", hash);

        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode,
            await response.Content.ReadAsStringAsync());
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var id = document.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 60);
        Assert.AreEqual(RunStatus.Completed, manifest.Status);
        var view = await host.Client.GetAsync($"/api/runs/{id}");
        using var viewDocument = JsonDocument.Parse(await view.Content.ReadAsStringAsync());
        Assert.AreEqual("WorkspaceStrategies.PartialStrategy",
            viewDocument.RootElement.GetProperty("strategy").GetString());
    }

    [Test]
    public async Task SourcePathPastTheDeleteBudgetIsRefusedBeforeAnyRunFolder()
    {
        var roots = BacktestTestSupport.NewScratch("ws-real-too-deep");
        File.WriteAllText(Path.Combine(roots.Strategy, "Good.cs"), StrategySource);
        // 17 path segments: one past the run delete budget (source/ consumes one level).
        const string deepRelative = "shared/a/b/c/d/e/f/g/h/i/j/k/l/m/n/o/Helper.cs";
        var deepPath = Path.Combine(roots.Strategy, deepRelative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(deepPath)!);
        File.WriteAllText(deepPath, HelperSource);
        await using var host = await StartRealCompileHost(roots);
        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Good.cs");

        var response = await WorkspaceRunApiTests.PostRun(host, "Good.cs", hash);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode,
            await response.Content.ReadAsStringAsync());
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        StringAssert.Contains(deepRelative, document.RootElement.GetProperty("error").GetString(),
            "the 400 names the file that exceeds the delete budget");
        var runs = await host.Client.GetAsync("/api/runs");
        using var runsDocument = JsonDocument.Parse(await runs.Content.ReadAsStringAsync());
        Assert.AreEqual(0, runsDocument.RootElement.GetArrayLength(), "no run folder may be created");
    }

    [Test]
    public async Task SourcePathAtTheDeleteBudgetRunsAndDeletes()
    {
        var roots = BacktestTestSupport.NewScratch("ws-real-at-budget");
        File.WriteAllText(Path.Combine(roots.Strategy, "Good.cs"), StrategySource);
        // Exactly 16 path segments: at the run delete budget, so the run must stay deletable.
        const string deepRelative = "shared/a/b/c/d/e/f/g/h/i/j/k/l/m/n/Helper.cs";
        var deepPath = Path.Combine(roots.Strategy, deepRelative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(deepPath)!);
        File.WriteAllText(deepPath, HelperSource);
        await using var host = await StartRealCompileHost(roots);
        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Good.cs");

        var response = await WorkspaceRunApiTests.PostRun(host, "Good.cs", hash);
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode,
            await response.Content.ReadAsStringAsync());
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var id = document.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 60);
        Assert.AreEqual(RunStatus.Completed, manifest.Status);
        var runFolder = Path.Combine(roots.Results, id);
        Assert.IsTrue(File.Exists(Path.Combine(runFolder, "source",
            deepRelative.Replace('/', Path.DirectorySeparatorChar))), "the deep source is stored");

        await DeleteWorkspaceRun(host, id);
        Assert.IsFalse(Directory.Exists(runFolder), "the run deletes at the budget limit");
    }

    [Test]
    public async Task SourcePathPastTheDeleteByteBudgetIsRefusedBeforeAnyRunFolder()
    {
        var roots = BacktestTestSupport.NewScratch("ws-real-too-long");
        File.WriteAllText(Path.Combine(roots.Strategy, "Good.cs"), StrategySource);
        // 16 segments (within the depth budget) whose source/-prefixed path exceeds 1024 bytes.
        var deepRelative = "shared/" + string.Join("/", Enumerable.Repeat(new string('a', 67), 14))
            + "/" + new string('b', 60) + ".cs";
        var deepPath = Path.Combine(roots.Strategy, deepRelative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(deepPath)!);
        File.WriteAllText(deepPath, HelperSource);
        await using var host = await StartRealCompileHost(roots);
        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Good.cs");

        var response = await WorkspaceRunApiTests.PostRun(host, "Good.cs", hash);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode,
            await response.Content.ReadAsStringAsync());
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        StringAssert.Contains(deepRelative, document.RootElement.GetProperty("error").GetString(),
            "the 400 names the file that exceeds the delete byte budget");
        var runs = await host.Client.GetAsync("/api/runs");
        using var runsDocument = JsonDocument.Parse(await runs.Content.ReadAsStringAsync());
        Assert.AreEqual(0, runsDocument.RootElement.GetArrayLength(), "no run folder may be created");
    }

    [Test]
    public async Task AnotherRunAdmittedDuringTheCompileIsRefusedAtAdmission()
    {
        var roots = BacktestTestSupport.NewScratch("ws-real-admission-race");
        File.WriteAllText(Path.Combine(roots.Strategy, "Good.cs"), StrategySource);
        Directory.CreateDirectory(Path.Combine(roots.Strategy, "shared"));
        File.WriteAllText(Path.Combine(roots.Strategy, "shared", "Helper.cs"), HelperSource);
        var checkout = BacktestTestSupport.RepoRoot;
        foreach (var name in new[]
                 {
                     "QuantConnect.Algorithm.WLStyle.dll", "QuantConnect.Algorithm.Framework.dll",
                     "QuantConnect.Algorithm.dll", "QuantConnect.Common.dll", "QuantConnect.Indicators.dll"
                 })
        {
            Assume.That(File.Exists(Path.Combine(checkout, "Launcher", "bin", "Release", name)),
                "Release solution not built: missing " + name);
        }
        Assume.That(File.Exists(RealDotnet()), "real dotnet not found");
        WorkspaceRunApiTests.AddRunReferences(roots, real: true);
        // A deterministic slow start in front of the real compiler, and a launcher that stays active.
        var slowDotnet = WorkspaceRunApiTests.WriteFakeDotnet(roots,
            "sleep 3\nexec \"" + RealDotnet() + "\" \"$@\"");
        var overrides = WorkspaceRunApiTests.EditorOverrides(roots, slowDotnet);
        overrides["Studio:Editor:TimeoutSeconds"] = "300";
        overrides["Studio:Backtests:LauncherAssembly"] = "fixtures/hang-launcher.py";
        await using var host = await BacktestHostFixture.StartAsync(roots, overrides);
        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Good.cs");

        var pending = WorkspaceRunApiTests.PostRun(host, "Good.cs", hash);
        await Task.Delay(500);
        var builtIn = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
        Assert.AreEqual(HttpStatusCode.Accepted, builtIn.StatusCode,
            await builtIn.Content.ReadAsStringAsync());
        using var builtInDocument = JsonDocument.Parse(await builtIn.Content.ReadAsStringAsync());
        var activeId = builtInDocument.RootElement.GetProperty("id").GetString()!;

        var response = await pending;
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode,
            await response.Content.ReadAsStringAsync());
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("another-run-active", document.RootElement.GetProperty("error").GetString(),
            "the admission re-check refuses the workspace run");

        var runs = await host.Client.GetAsync("/api/runs");
        using var runsDocument = JsonDocument.Parse(await runs.Content.ReadAsStringAsync());
        Assert.AreEqual(1, runsDocument.RootElement.GetArrayLength(), "only the built-in run exists");
        Assert.AreEqual(activeId, runsDocument.RootElement[0].GetProperty("id").GetString());

        var cancel = await host.PostAsync($"/api/runs/{activeId}/cancel", new { });
        Assert.AreEqual(HttpStatusCode.Accepted, cancel.StatusCode);
        await BacktestTestSupport.WaitForTerminal(host, activeId, 30);
    }

    [Test]
    public async Task AlteredAndOversizedStoredSourcesGive409()
    {
        var roots = BacktestTestSupport.NewScratch("ws-real-source-409");
        File.WriteAllText(Path.Combine(roots.Strategy, "Good.cs"), StrategySource);
        Directory.CreateDirectory(Path.Combine(roots.Strategy, "shared"));
        File.WriteAllText(Path.Combine(roots.Strategy, "shared", "Helper.cs"), HelperSource);
        await using var host = await StartRealCompileHost(roots);
        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Good.cs");
        var response = await WorkspaceRunApiTests.PostRun(host, "Good.cs", hash);
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode,
            await response.Content.ReadAsStringAsync());
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var id = document.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 60);
        Assert.AreEqual(RunStatus.Completed, manifest.Status);

        var stored = Path.Combine(roots.Results, id, "source", "Good.cs");
        // The stored source is read-only; the owner can still chmod it for this test.
        File.SetUnixFileMode(stored, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.WriteAllText(stored, StrategySource + "// altered after the run\n");
        var altered = await host.Client.GetAsync($"/api/runs/{id}/source");
        Assert.AreEqual(HttpStatusCode.Conflict, altered.StatusCode);
        using var alteredDocument = JsonDocument.Parse(await altered.Content.ReadAsStringAsync());
        Assert.AreEqual("source-changed", alteredDocument.RootElement.GetProperty("error").GetString());

        File.SetUnixFileMode(stored, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.WriteAllBytes(stored, new byte[1_048_576 + 1]);
        var oversized = await host.Client.GetAsync($"/api/runs/{id}/source");
        Assert.AreEqual(HttpStatusCode.Conflict, oversized.StatusCode,
            "an oversized stored file is refused");
        using var oversizedDocument = JsonDocument.Parse(await oversized.Content.ReadAsStringAsync());
        Assert.AreEqual("source-changed", oversizedDocument.RootElement.GetProperty("error").GetString());
    }
}
