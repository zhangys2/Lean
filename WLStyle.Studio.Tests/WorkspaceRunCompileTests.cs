using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;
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
}
