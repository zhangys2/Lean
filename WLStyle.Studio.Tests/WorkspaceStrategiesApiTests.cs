using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;
using WLStyle.Studio.Editor;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// Strategy file endpoints: list, template create (class name from the file name, no-replace),
/// clone (workspace file with settings copied under a new id; catalog built-in matched by parsed
/// type), rename keeping the id (and past runs), delete to the recoverable trash with list and
/// restore, restore-from-run with differing shared files, refusal while a compile runs, and
/// interrupted operations losing neither file.
/// </summary>
[TestFixture]
public class WorkspaceStrategiesApiTests
{
    private const string StrategyText =
        "using QuantConnect;\n" +
        "using QuantConnect.Algorithm.WLStyle;\n" +
        "namespace WorkspaceStrategies\n" +
        "{\n" +
        "    public sealed class OldStrategy : WLStrategyBase\n" +
        "    {\n" +
        "        public override void Initialize()\n" +
        "        {\n" +
        "            SetStartDate(2013, 10, 7);\n" +
        "            SetEndDate(2013, 10, 11);\n" +
        "            SetCash(100000);\n" +
        "            AddEquity(\"SPY\", Resolution.Minute);\n" +
        "        }\n" +
        "        protected override void Initialize(BarHistory bars)\n" +
        "        {\n" +
        "            var fast = AddParameter(\"Fast\", 10, 5, 15, 1);\n" +
        "        }\n" +
        "        protected override void Execute(BarHistory bars, int idx)\n" +
        "        {\n" +
        "        }\n" +
        "    }\n" +
        "}\n";

    private static string RealDotnet()
    {
        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet");
        return Path.Combine(dotnetRoot, "dotnet");
    }

    private static async Task<BacktestHostFixture> StartFakeHost(BacktestRoots roots, string dotnetBody = "exit 0")
    {
        WorkspaceRunApiTests.AddRunReferences(roots, real: false);
        var dotnet = WorkspaceRunApiTests.WriteFakeDotnet(roots, dotnetBody);
        return await BacktestHostFixture.StartAsync(roots, WorkspaceRunApiTests.EditorOverrides(roots, dotnet));
    }

    private static async Task<BacktestHostFixture> StartRealCompileHost(BacktestRoots roots)
    {
        var dotnet = RealDotnet();
        if (!File.Exists(dotnet))
        {
            Assert.Inconclusive("real dotnet not found: " + dotnet);
        }
        WorkspaceRunApiTests.AddRunReferences(roots, real: true);
        var overrides = WorkspaceRunApiTests.EditorOverrides(roots, dotnet);
        overrides["Studio:Editor:TimeoutSeconds"] = "300";
        return await BacktestHostFixture.StartAsync(roots, overrides);
    }

    /// <summary>
    /// A host with the real engine references (the semantic clone analysis binds against them)
    /// but a fake dotnet: cloning itself starts no compile.
    /// </summary>
    private static async Task<BacktestHostFixture> StartRealReferenceHost(BacktestRoots roots)
    {
        var launcherDir = Path.Combine(BacktestTestSupport.RepoRoot, "Launcher", "bin", "Release");
        if (!File.Exists(Path.Combine(launcherDir, "QuantConnect.Algorithm.WLStyle.dll")))
        {
            Assert.Inconclusive("Release solution not built");
        }
        WorkspaceRunApiTests.AddRunReferences(roots, real: true);
        var dotnet = WorkspaceRunApiTests.WriteFakeDotnet(roots, "exit 0");
        return await BacktestHostFixture.StartAsync(roots, WorkspaceRunApiTests.EditorOverrides(roots, dotnet));
    }

    /// <summary>A host whose Lean checkout is the repo, so built-in sources and Release references exist.</summary>
    private static async Task<BacktestHostFixture> StartRepoLeanHost(BacktestRoots scratch)
    {
        var checkout = BacktestTestSupport.RepoRoot;
        var dotnet = RealDotnet();
        if (!File.Exists(dotnet) || !File.Exists(Path.Combine(checkout, "Launcher", "bin", "Release",
                "QuantConnect.Lean.Launcher.dll")))
        {
            Assert.Inconclusive("Release solution not built");
        }
        var roots = scratch with { Lean = checkout, Data = Path.Combine(checkout, "Data") };
        var overrides = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Studio:Backtests:LauncherKind"] = "dotnet",
            ["Studio:Backtests:LauncherConfig"] = "Launcher/config.json",
            ["Studio:Backtests:LauncherAssembly"] = "Launcher/bin/Release/QuantConnect.Lean.Launcher.dll",
            ["Studio:Backtests:AlgorithmAssembly"] = "Launcher/bin/Release/QuantConnect.Algorithm.CSharp.dll",
            ["Studio:Backtests:WorkingDirectory"] = "Launcher/bin/Release",
            ["Studio:Backtests:DotnetPath"] = dotnet,
            ["Studio:Backtests:TimeoutSeconds"] = "180",
            ["Studio:Editor:DotnetPath"] = dotnet,
            ["Studio:Editor:Configuration"] = "Release",
            ["Studio:Editor:BuildRoot"] = Path.Combine(WorkspaceRunApiTests.ScratchParent(scratch), "build"),
            ["Studio:Editor:TimeoutSeconds"] = "300"
        };
        return await BacktestHostFixture.StartAsync(roots, overrides);
    }

    private static Task<HttpResponseMessage> Post(BacktestHostFixture host, string path, object body) =>
        host.PostAsync(path, body);

    [Test]
    public async Task ListShowsWorkspaceFilesAndReadOnlyBuiltIns()
    {
        var roots = BacktestTestSupport.NewScratch("ws-str-list");
        WorkspaceRunApiTests.AddRunReferences(roots, real: true);
        File.WriteAllText(Path.Combine(roots.Strategy, "Alpha.cs"), StrategyText);
        Directory.CreateDirectory(Path.Combine(roots.Strategy, "shared"));
        File.WriteAllText(Path.Combine(roots.Strategy, "shared", "Helper.cs"), "public class Helper { }\n");
        Directory.CreateDirectory(Path.Combine(roots.Strategy, "sub"));
        File.WriteAllText(Path.Combine(roots.Strategy, "sub", "Beta.cs"), StrategyText);
        await using var host = await BacktestHostFixture.StartAsync(roots,
            WorkspaceRunApiTests.EditorOverrides(roots, WorkspaceRunApiTests.WriteFakeDotnet(roots, "exit 0")));

        var response = await host.Client.GetAsync("/api/workspace/strategies");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var workspace = document.RootElement.GetProperty("workspace").EnumerateArray()
            .ToDictionary(item => item.GetProperty("path").GetString()!, StringComparer.Ordinal);
        Assert.That(workspace.Keys, Is.EqualTo(new[] { "Alpha.cs", "shared/Helper.cs", "sub/Beta.cs" }));
        Assert.IsTrue(workspace["shared/Helper.cs"].GetProperty("shared").GetBoolean());
        Assert.IsFalse(workspace["Alpha.cs"].GetProperty("shared").GetBoolean());
        Assert.AreEqual("sub", workspace["sub/Beta.cs"].GetProperty("folder").GetString());
        Assert.AreEqual("Beta", workspace["sub/Beta.cs"].GetProperty("name").GetString());
        Assert.AreEqual(JsonValueKind.Null, workspace["Alpha.cs"].GetProperty("folder").ValueKind);

        var builtIns = document.RootElement.GetProperty("builtIns").EnumerateArray().ToArray();
        Assert.IsNotEmpty(builtIns, "the real fixture assembly lists built-in strategies");
        Assert.IsTrue(builtIns.All(item => item.GetProperty("readOnly").GetBoolean()));
        Assert.IsTrue(builtIns.Any(item =>
            item.GetProperty("typeName").GetString() == "QuantConnect.Algorithm.CSharp.WLStyle.SmaCrossWLStyle"));
        // Every built-in carries cloneable and a reason from the same code the clone uses; this
        // scratch host has no Lean checkout sources, so none is cloneable and each says why.
        Assert.IsTrue(builtIns.All(item => !item.GetProperty("cloneable").GetBoolean()));
        Assert.IsTrue(builtIns.All(item =>
            !string.IsNullOrEmpty(item.GetProperty("reason").GetString())));
    }

    [Test]
    public async Task CreateFromTemplateValidatesNamesAndNeverOverwrites()
    {
        var roots = BacktestTestSupport.NewScratch("ws-str-create");
        await using var host = await StartFakeHost(roots);

        var created = await Post(host, "/api/workspace/strategies/create", new { path = "MyStrategy.cs" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var text = File.ReadAllText(Path.Combine(roots.Strategy, "MyStrategy.cs"));
        Assert.That(text, Does.Contain("class MyStrategy : WLStrategyBase"));
        Assert.That(text, Does.Contain("AddParameter(\"Fast\", 10, 5, 15, 1)"));
        using var createdDocument = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        Assert.AreEqual(SourceHash.Compute(File.ReadAllBytes(Path.Combine(roots.Strategy, "MyStrategy.cs"))),
            createdDocument.RootElement.GetProperty("sourceHash").GetString());

        foreach (var path in new[] { "class.cs", "1Bad.cs", "My-Strategy.cs" })
        {
            var bad = await Post(host, "/api/workspace/strategies/create", new { path });
            Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode, path);
        }
        var existing = await Post(host, "/api/workspace/strategies/create", new { path = "MyStrategy.cs" });
        Assert.AreEqual(HttpStatusCode.Conflict, existing.StatusCode);
        var traversal = await Post(host, "/api/workspace/strategies/create", new { path = "../escape.cs" });
        Assert.AreEqual(HttpStatusCode.BadRequest, traversal.StatusCode);
        var dotSegment = await Post(host, "/api/workspace/strategies/create", new { path = ".studio/x.cs" });
        Assert.AreEqual(HttpStatusCode.BadRequest, dotSegment.StatusCode);

        // Two simultaneous creates: exactly one wins.
        var first = Post(host, "/api/workspace/strategies/create", new { path = "Race.cs" });
        var second = Post(host, "/api/workspace/strategies/create", new { path = "Race.cs" });
        var statuses = new[] { (await first).StatusCode, (await second).StatusCode };
        Assert.AreEqual(1, statuses.Count(s => s == HttpStatusCode.Created));
        Assert.AreEqual(1, statuses.Count(s => s == HttpStatusCode.Conflict));
    }

    [Test]
    public async Task GitRepositoryListingCreateEditAndRunNeverChangeHeadOrRefs()
    {
        var roots = BacktestTestSupport.NewScratch("ws-str-git-repo");
        string Git(params string[] args)
        {
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = roots.Strategy,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new AssertionException("could not start git");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            Assert.That(process.WaitForExit(30_000), Is.True, "git timed out: " + string.Join(' ', args));
            Assert.That(process.ExitCode, Is.Zero, $"git {string.Join(' ', args)}: {error.Result}");
            return output.Result.Trim();
        }

        Git("init", "--quiet");
        Git("config", "user.email", "studio-tests@example.invalid");
        Git("config", "user.name", "Studio Tests");
        File.WriteAllText(Path.Combine(roots.Strategy, "Seed.cs"), StrategyText);
        Git("add", "--", "Seed.cs");
        Git("commit", "--quiet", "-m", "fixture");
        File.WriteAllText(Path.Combine(roots.Strategy, ".git", "Hidden.cs"), "this is not valid C#");
        var head = Git("rev-parse", "HEAD");
        var refs = Git("show-ref");
        void AssertGitUnchanged()
        {
            Assert.AreEqual(head, Git("rev-parse", "HEAD"), "Studio changed git HEAD");
            Assert.AreEqual(refs, Git("show-ref"), "Studio changed git refs");
        }

        await using var host = await StartRealCompileHost(roots);
        var listing = await host.Client.GetAsync("/api/workspace/strategies");
        Assert.AreEqual(HttpStatusCode.OK, listing.StatusCode);
        using (var document = JsonDocument.Parse(await listing.Content.ReadAsStringAsync()))
        {
            var paths = document.RootElement.GetProperty("workspace").EnumerateArray()
                .Select(item => item.GetProperty("path").GetString()).ToArray();
            Assert.Contains("Seed.cs", paths);
            Assert.IsFalse(paths.Any(path => path.StartsWith(".git", StringComparison.Ordinal)));
        }
        var files = await host.Client.GetAsync("/api/editor/files");
        Assert.AreEqual(HttpStatusCode.OK, files.StatusCode);
        using (var document = JsonDocument.Parse(await files.Content.ReadAsStringAsync()))
        {
            var paths = document.RootElement.GetProperty("files").EnumerateArray().Select(item => item.GetString()).ToArray();
            Assert.Contains("Seed.cs", paths);
            Assert.IsFalse(paths.Any(path => path.StartsWith(".git", StringComparison.Ordinal)));
        }
        AssertGitUnchanged();

        var created = await Post(host, "/api/workspace/strategies/create", new { path = "GitStrategy.cs" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        AssertGitUnchanged();

        var path = Path.Combine(roots.Strategy, "GitStrategy.cs");
        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "GitStrategy.cs");
        var edited = await host.PutAsync("/api/editor/files/GitStrategy.cs", new
        {
            text = File.ReadAllText(path) + "\n// edited through Studio\n",
            baseSourceHash = hash
        });
        Assert.AreEqual(HttpStatusCode.OK, edited.StatusCode, await edited.Content.ReadAsStringAsync());
        AssertGitUnchanged();

        hash = await WorkspaceRunApiTests.SourceHashOf(host, "GitStrategy.cs");
        var started = await WorkspaceRunApiTests.PostRun(host, "GitStrategy.cs", hash, new BacktestSettings
        {
            Dataset = "local-lean",
            Symbols = new[] { "SPY" },
            Sizer = "Quantity"
        });
        Assert.AreEqual(HttpStatusCode.Accepted, started.StatusCode, await started.Content.ReadAsStringAsync());
        using var startedDocument = JsonDocument.Parse(await started.Content.ReadAsStringAsync());
        var runId = startedDocument.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, runId, 120);
        Assert.AreEqual(RunStatus.Completed, manifest.Status,
            "run failed: " + manifest.FailureCode + " " + manifest.FailureReason);
        var source = await host.Client.GetAsync($"/api/runs/{runId}/source");
        Assert.AreEqual(HttpStatusCode.OK, source.StatusCode, await source.Content.ReadAsStringAsync());
        using (var document = JsonDocument.Parse(await source.Content.ReadAsStringAsync()))
        {
            var paths = document.RootElement.GetProperty("files").EnumerateArray()
                .Select(item => item.GetProperty("path").GetString()).ToArray();
            Assert.Contains("GitStrategy.cs", paths);
            Assert.IsFalse(paths.Any(path => path.StartsWith(".git", StringComparison.Ordinal)));
        }
        AssertGitUnchanged();
    }

    [Test]
    public async Task CloneWorkspaceFileRenamesClassAndCopiesSettingsWithNewId()
    {
        var roots = BacktestTestSupport.NewScratch("ws-str-clone");
        File.WriteAllText(Path.Combine(roots.Strategy, "Old.cs"), StrategyText);
        await using var host = await StartRealReferenceHost(roots);

        using var empty = await GetSettings(host, "Old.cs");
        var put = await host.PutAsync("/api/workspace/settings?path=Old.cs", new
        {
            baseRevision = empty.RootElement.GetProperty("revision").GetString(),
            settings = new { symbols = new[] { "SPY" }, resolution = "Minute" }
        });
        Assert.AreEqual(HttpStatusCode.OK, put.StatusCode);
        using var putDocument = JsonDocument.Parse(await put.Content.ReadAsStringAsync());
        var sourceId = putDocument.RootElement.GetProperty("id").GetString();

        var cloned = await Post(host, "/api/workspace/strategies/clone",
            new { path = "NewStrategy.cs", sourcePath = "Old.cs" });
        Assert.AreEqual(HttpStatusCode.Created, cloned.StatusCode, await cloned.Content.ReadAsStringAsync());

        var text = File.ReadAllText(Path.Combine(roots.Strategy, "NewStrategy.cs"));
        Assert.That(text, Does.Contain("class NewStrategy"));
        Assert.That(text, Does.Not.Contain("OldStrategy"));

        using var source = await GetSettings(host, "Old.cs");
        using var copy = await GetSettings(host, "NewStrategy.cs");
        Assert.AreEqual(sourceId, source.RootElement.GetProperty("id").GetString());
        Assert.AreNotEqual(sourceId, copy.RootElement.GetProperty("id").GetString(), "the copy gets a new id");
        Assert.AreEqual("SPY", copy.RootElement.GetProperty("settings").GetProperty("symbols")[0].GetString());

        var existing = await Post(host, "/api/workspace/strategies/clone",
            new { path = "NewStrategy.cs", sourcePath = "Old.cs" });
        Assert.AreEqual(HttpStatusCode.Conflict, existing.StatusCode);
        var missing = await Post(host, "/api/workspace/strategies/clone",
            new { path = "Other.cs", sourcePath = "Nope.cs" });
        Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
        var both = await Post(host, "/api/workspace/strategies/clone",
            new { path = "Other.cs", sourcePath = "Old.cs", builtIn = "X" });
        Assert.AreEqual(HttpStatusCode.BadRequest, both.StatusCode);
    }

    [Test]
    public async Task CloneAnalysesWithTheReleaseConfigurationLikeARunBuild()
    {
        // The clone analysis parses with the Release symbols a workspace run build uses, not the
        // editor's own configuration: a strategy class declared inside #if RELEASE exists for the
        // run build and is cloned, even though the editor configuration is the Debug default
        // under which the class would not exist at all.
        var roots = BacktestTestSupport.NewScratch("ws-str-clone-config");
        File.WriteAllText(Path.Combine(roots.Strategy, "Rel.cs"),
            "using QuantConnect;\n" +
            "using QuantConnect.Algorithm.WLStyle;\n" +
            "#if RELEASE\n" +
            "namespace WorkspaceStrategies\n" +
            "{\n" +
            "    public sealed class RelStrategy : WLStrategyBase\n" +
            "    {\n" +
            "        public override void Initialize()\n" +
            "        {\n" +
            "            SetStartDate(2013, 10, 7);\n" +
            "            SetEndDate(2013, 10, 11);\n" +
            "            SetCash(100000);\n" +
            "            AddEquity(\"SPY\", Resolution.Minute);\n" +
            "        }\n" +
            "        protected override void Execute(BarHistory bars, int idx)\n" +
            "        {\n" +
            "        }\n" +
            "    }\n" +
            "}\n" +
            "#endif\n");
        await using var host = await StartRealReferenceHost(roots);

        var cloned = await Post(host, "/api/workspace/strategies/clone",
            new { path = "Copy.cs", sourcePath = "Rel.cs" });
        Assert.AreEqual(HttpStatusCode.Created, cloned.StatusCode,
            await cloned.Content.ReadAsStringAsync());
        var text = File.ReadAllText(Path.Combine(roots.Strategy, "Copy.cs"));
        Assert.That(text, Does.Contain("class Copy"));
        Assert.That(text, Does.Not.Contain("RelStrategy"));
    }

    [Test]
    public async Task NewFileThroughTheEditorApiDoesNotInheritALeftOver()
    {
        var roots = BacktestTestSupport.NewScratch("ws-str-newfile-leftover");
        File.WriteAllText(Path.Combine(roots.Strategy, "Sma.cs"), StrategyText);
        await using var host = await StartFakeHost(roots);

        // Settings exist for Sma.cs (a run or a save created them).
        using var empty = await GetSettings(host, "Sma.cs");
        var put = await host.PutAsync("/api/workspace/settings?path=Sma.cs", new
        {
            baseRevision = empty.RootElement.GetProperty("revision").GetString(),
            settings = new { symbols = new[] { "SPY" } }
        });
        Assert.AreEqual(HttpStatusCode.OK, put.StatusCode, await put.Content.ReadAsStringAsync());
        using var putDocument = JsonDocument.Parse(await put.Content.ReadAsStringAsync());
        var oldId = putDocument.RootElement.GetProperty("id").GetString();

        // The source disappears outside Studio (the workspace may be a git checkout): the
        // settings file is now a leftover.
        File.Delete(Path.Combine(roots.Strategy, "Sma.cs"));

        // The editor's New File action creates the file again through PUT with an empty base hash.
        var created = await host.PutAsync("/api/editor/files/Sma.cs", new { text = "", baseSourceHash = "" });
        Assert.AreEqual(HttpStatusCode.OK, created.StatusCode, await created.Content.ReadAsStringAsync());

        // The new file inherits nothing: no id, no symbols.
        using var settings = await GetSettings(host, "Sma.cs");
        Assert.AreEqual(JsonValueKind.Null, settings.RootElement.GetProperty("id").ValueKind,
            "the new file does not inherit the leftover id");
        Assert.AreEqual(0, settings.RootElement.GetProperty("settings").GetProperty("symbols").GetArrayLength());

        // The leftover bytes are preserved under a dot-name the settings API never reads.
        var strategiesDir = Path.Combine(roots.Strategy, ".studio", "strategies");
        var aside = Directory.GetFiles(strategiesDir, ".leftover-*");
        Assert.AreEqual(1, aside.Length, "the leftover is moved aside without loss");
        StringAssert.Contains(oldId, File.ReadAllText(aside[0]));
    }

    [Test]
    public async Task RestoreRefusesAnIdenticalTargetFileWhileTheEntryHoldsItsSource()
    {
        var roots = BacktestTestSupport.NewScratch("ws-str-restore-equal");
        File.WriteAllText(Path.Combine(roots.Strategy, "Sma.cs"), StrategyText);
        await using var host = await StartFakeHost(roots);
        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Sma.cs");

        var deleted = await Post(host, "/api/workspace/strategies/delete",
            new { path = "Sma.cs", sourceHash = hash });
        Assert.AreEqual(HttpStatusCode.OK, deleted.StatusCode, await deleted.Content.ReadAsStringAsync());
        using var deletedDocument = JsonDocument.Parse(await deleted.Content.ReadAsStringAsync());
        var trashId = deletedDocument.RootElement.GetProperty("trashId").GetString();

        // The exact same bytes back at the target: equal bytes do not prove identity, so the
        // restore is a 409 while the entry still holds its own source.
        File.WriteAllText(Path.Combine(roots.Strategy, "Sma.cs"), StrategyText);
        var restore = await Post(host, "/api/workspace/trash/restore", new { id = trashId });
        Assert.AreEqual(HttpStatusCode.Conflict, restore.StatusCode,
            await restore.Content.ReadAsStringAsync());
        Assert.AreEqual(StrategyText, File.ReadAllText(Path.Combine(roots.Strategy, "Sma.cs")),
            "the existing file is untouched");
        var trash = await host.Client.GetAsync("/api/workspace/trash");
        using var trashDocument = JsonDocument.Parse(await trash.Content.ReadAsStringAsync());
        Assert.AreEqual(1, trashDocument.RootElement.GetProperty("entries").GetArrayLength(),
            "the entry is kept complete");
    }

    [Test]
    public async Task CloneBuiltInMatchesByParsedTypeAndRenames()
    {
        var scratch = BacktestTestSupport.NewScratch("ws-str-clone-builtin");
        await using var host = await StartRepoLeanHost(scratch);

        var cloned = await Post(host, "/api/workspace/strategies/clone",
            new { path = "MySma.cs", builtIn = "QuantConnect.Algorithm.CSharp.WLStyle.SmaCrossWLStyle" });
        Assert.AreEqual(HttpStatusCode.Created, cloned.StatusCode, await cloned.Content.ReadAsStringAsync());
        var text = File.ReadAllText(Path.Combine(scratch.Strategy, "MySma.cs"));
        Assert.That(text, Does.Contain("class MySma"));
        Assert.That(text, Does.Not.Contain("class SmaCrossWLStyle"));

        var unknown = await Post(host, "/api/workspace/strategies/clone",
            new { path = "Other.cs", builtIn = "QuantConnect.Algorithm.CSharp.WLStyle.DoesNotExist" });
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    /// <summary>
    /// The built-ins a clone can accept, held explicitly by the test (not derived from the code
    /// under test): the catalog types whose source file in Algorithm.CSharp/WLStyle declares
    /// exactly one runnable strategy. The seven WLPhase4Transactions* types share one file that
    /// declares seven runnable strategies, and the WLStyle* types at the checkout root have no
    /// source file in that directory.
    /// </summary>
    private static readonly string[] ExpectedCloneableBuiltIns =
    {
        "QuantConnect.Algorithm.CSharp.WLStyle.BollingerSqueezeWLStyle",
        "QuantConnect.Algorithm.CSharp.WLStyle.DualMomentumRotationWLStyle",
        "QuantConnect.Algorithm.CSharp.WLStyle.SmaCrossWLStyle",
        "QuantConnect.Algorithm.CSharp.WLStyle.StudioSmaCrossWLStyle",
        "QuantConnect.Algorithm.CSharp.WLStyle.WLParityDemo",
        "QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4HooksRegressionAlgorithm",
        "QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4OptimizerRegressionAlgorithm",
        "QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4ParameterExportRegressionAlgorithm",
        "QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4PortfolioRegressionAlgorithm",
        "QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4ScoreCardRegressionAlgorithm",
        "QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4SizingRegressionAlgorithm",
        "QuantConnect.Algorithm.CSharp.WLStyle.WLStudioChartRegressionAlgorithm"
    };

    [Test]
    public async Task CloneableBuiltInsMatchAnExplicitListAndEachCloneCompiles()
    {
        var scratch = BacktestTestSupport.NewScratch("ws-str-clone-all");
        await using var host = await StartRepoLeanHost(scratch);

        // The strategies list advertises exactly the explicit cloneable set, with a reason for
        // every built-in that is not cloneable.
        var list = await host.Client.GetAsync("/api/workspace/strategies");
        using var listDocument = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        var builtIns = listDocument.RootElement.GetProperty("builtIns").EnumerateArray()
            .ToDictionary(item => item.GetProperty("typeName").GetString()!, StringComparer.Ordinal);
        var actualCloneable = builtIns.Where(pair => pair.Value.GetProperty("cloneable").GetBoolean())
            .Select(pair => pair.Key)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.That(actualCloneable, Is.EqualTo(ExpectedCloneableBuiltIns.OrderBy(name => name, StringComparer.Ordinal).ToArray()),
            "the list advertises exactly the explicitly expected cloneable built-ins");
        foreach (var (typeName, item) in builtIns)
        {
            if (!item.GetProperty("cloneable").GetBoolean())
            {
                Assert.IsFalse(string.IsNullOrEmpty(item.GetProperty("reason").GetString()),
                    typeName + " is not cloneable and must carry a reason");
            }
        }

        // Every explicitly expected cloneable built-in clones and compiles.
        var cloned = 0;
        var failures = new List<string>();
        foreach (var typeName in ExpectedCloneableBuiltIns)
        {
            var path = "Clone" + cloned + ".cs";
            var response = await Post(host, "/api/workspace/strategies/clone",
                new { path, builtIn = typeName });
            if (response.StatusCode != HttpStatusCode.Created)
            {
                failures.Add(typeName + " clone refused: " + await response.Content.ReadAsStringAsync());
                continue;
            }
            cloned++;

            var hash = await WorkspaceRunApiTests.SourceHashOf(host, path);
            var compileService = host.Services.GetRequiredService<CompileService>();
            var result = await compileService.CompileWorkspaceAsync(
                new CompileRequestDto(hash, path), CancellationToken.None);
            if (result.Outcome != WorkspaceCompileOutcome.Success)
            {
                failures.Add(typeName + ": " + string.Join("; ", result.Diagnostics
                    .Where(d => d.Severity == "error")
                    .Select(d => d.Code + " " + d.Message)));
            }
        }
        Assert.AreEqual(ExpectedCloneableBuiltIns.Length, cloned);
        Assert.IsEmpty(failures, "every cloneable built-in must compile as a clone: " +
            string.Join(" | ", failures));

        // A built-in whose source file declares several runnable strategies is refused (400),
        // because the single-file copy could never run.
        var multi = await Post(host, "/api/workspace/strategies/clone",
            new { path = "Multi.cs", builtIn = "QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4TransactionsGapRegressionAlgorithm" });
        Assert.AreEqual(HttpStatusCode.BadRequest, multi.StatusCode,
            await multi.Content.ReadAsStringAsync());
        Assert.IsFalse(File.Exists(Path.Combine(scratch.Strategy, "Multi.cs")));

        // A particular target name can still be refused: BollingerSqueezeWLStyle's source already
        // declares BollingerSqueezeSignal, so cloning to that class name would not recompile.
        var collision = await Post(host, "/api/workspace/strategies/clone",
            new { path = "BollingerSqueezeSignal.cs", builtIn = "QuantConnect.Algorithm.CSharp.WLStyle.BollingerSqueezeWLStyle" });
        Assert.AreEqual(HttpStatusCode.BadRequest, collision.StatusCode,
            await collision.Content.ReadAsStringAsync());
        Assert.IsFalse(File.Exists(Path.Combine(scratch.Strategy, "BollingerSqueezeSignal.cs")));

        // A built-in with no source file in Algorithm.CSharp/WLStyle is a 404.
        var noSource = await Post(host, "/api/workspace/strategies/clone",
            new { path = "NoSource.cs", builtIn = "QuantConnect.Algorithm.CSharp.WLStyleFillForwardRegressionAlgorithm" });
        Assert.AreEqual(HttpStatusCode.NotFound, noSource.StatusCode,
            await noSource.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task RenameKeepsTheIdAndPastRunsAreUntouched()
    {
        var roots = BacktestTestSupport.NewScratch("ws-str-rename");
        File.WriteAllText(Path.Combine(roots.Strategy, "Orig.cs"), StrategyText);
        await using var host = await StartRealCompileHost(roots);

        using var empty = await GetSettings(host, "Orig.cs");
        var put = await host.PutAsync("/api/workspace/settings?path=Orig.cs", new
        {
            baseRevision = empty.RootElement.GetProperty("revision").GetString(),
            settings = new { symbols = new[] { "SPY" } }
        });
        using var putDocument = JsonDocument.Parse(await put.Content.ReadAsStringAsync());
        var id = putDocument.RootElement.GetProperty("id").GetString();

        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Orig.cs");
        var run = await WorkspaceRunApiTests.PostRun(host, "Orig.cs", hash);
        Assert.AreEqual(HttpStatusCode.Accepted, run.StatusCode, await run.Content.ReadAsStringAsync());
        using var runDocument = JsonDocument.Parse(await run.Content.ReadAsStringAsync());
        var runId = runDocument.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, runId, 60);
        Assert.AreEqual(RunStatus.Completed, manifest.Status);
        Assert.AreEqual(id, manifest.StrategyId);

        var renamed = await Post(host, "/api/workspace/strategies/rename",
            new { path = "Orig.cs", newPath = "sub/Renamed.cs", sourceHash = hash });
        Assert.AreEqual(HttpStatusCode.OK, renamed.StatusCode, await renamed.Content.ReadAsStringAsync());

        Assert.IsFalse(File.Exists(Path.Combine(roots.Strategy, "Orig.cs")));
        Assert.IsTrue(File.Exists(Path.Combine(roots.Strategy, "sub", "Renamed.cs")));
        using var movedSettings = await GetSettings(host, "sub/Renamed.cs");
        Assert.AreEqual(id, movedSettings.RootElement.GetProperty("id").GetString(), "the id survives rename");

        // Past runs are untouched and still carry the same id and their recorded path.
        var view = await host.Client.GetAsync($"/api/runs/{runId}");
        using var viewDocument = JsonDocument.Parse(await view.Content.ReadAsStringAsync());
        Assert.AreEqual(id, viewDocument.RootElement.GetProperty("strategyId").GetString());
        using var manifestJson = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(roots.Results, runId, "manifest.json")));
        Assert.AreEqual("Orig.cs",
            manifestJson.RootElement.GetProperty("workspaceSource").GetProperty("workspacePath").GetString());

        // Conflicts: existing target and stale hash.
        var newHash = await WorkspaceRunApiTests.SourceHashOf(host, "sub/Renamed.cs");
        File.WriteAllText(Path.Combine(roots.Strategy, "Other.cs"), StrategyText);
        var existing = await Post(host, "/api/workspace/strategies/rename",
            new { path = "sub/Renamed.cs", newPath = "Other.cs", sourceHash = newHash });
        Assert.AreEqual(HttpStatusCode.Conflict, existing.StatusCode);
        var stale = await Post(host, "/api/workspace/strategies/rename",
            new { path = "sub/Renamed.cs", newPath = "Third.cs", sourceHash = "deadbeef" });
        Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode);

        // Same path: 400, and the settings (bytes and id) are untouched.
        var same = await Post(host, "/api/workspace/strategies/rename",
            new { path = "sub/Renamed.cs", newPath = "sub/Renamed.cs", sourceHash = newHash });
        Assert.AreEqual(HttpStatusCode.BadRequest, same.StatusCode,
            await same.Content.ReadAsStringAsync());
        using var afterSame = await GetSettings(host, "sub/Renamed.cs");
        Assert.AreEqual(id, afterSame.RootElement.GetProperty("id").GetString(),
            "a refused rename leaves the settings id untouched");
        Assert.IsTrue(File.Exists(Path.Combine(roots.Strategy, "sub", "Renamed.cs")));
    }

    [Test]
    public async Task RenameAndDeleteAreRefusedWhileACompileRuns()
    {
        var roots = BacktestTestSupport.NewScratch("ws-str-busy");
        File.WriteAllText(Path.Combine(roots.Strategy, "Alpha.cs"), StrategyText);
        await using var host = await StartFakeHost(roots, "sleep 5\nexit 0");
        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Alpha.cs");

        // A workspace run compile holds the same gate while the fake dotnet sleeps; the run
        // itself fails afterwards (no build output) and starts nothing.
        var compileService = host.Services.GetRequiredService<CompileService>();
        var compile = WorkspaceRunApiTests.PostRun(host, "Alpha.cs", hash);
        // Wait for the compile to actually be running instead of a fixed delay.
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!compileService.IsBusy && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
        Assert.IsTrue(compileService.IsBusy, "the compile is running");

        var rename = await Post(host, "/api/workspace/strategies/rename",
            new { path = "Alpha.cs", newPath = "Beta.cs", sourceHash = hash });
        Assert.AreEqual(HttpStatusCode.Conflict, rename.StatusCode);
        using var renameDocument = JsonDocument.Parse(await rename.Content.ReadAsStringAsync());
        Assert.AreEqual("compile-busy", renameDocument.RootElement.GetProperty("error").GetString());

        var delete = await Post(host, "/api/workspace/strategies/delete",
            new { path = "Alpha.cs", sourceHash = hash });
        Assert.AreEqual(HttpStatusCode.Conflict, delete.StatusCode);
        using var deleteDocument = JsonDocument.Parse(await delete.Content.ReadAsStringAsync());
        Assert.AreEqual("compile-busy", deleteDocument.RootElement.GetProperty("error").GetString());

        await compile; // the sleeping compile finishes on its own
        Assert.IsTrue(File.Exists(Path.Combine(roots.Strategy, "Alpha.cs")), "nothing moved");
    }

    [Test]
    public async Task DeleteListsAndRestoresFromTrash()
    {
        var roots = BacktestTestSupport.NewScratch("ws-str-trash");
        File.WriteAllText(Path.Combine(roots.Strategy, "Alpha.cs"), StrategyText);
        await using var host = await StartFakeHost(roots);
        using var empty = await GetSettings(host, "Alpha.cs");
        var put = await host.PutAsync("/api/workspace/settings?path=Alpha.cs", new
        {
            baseRevision = empty.RootElement.GetProperty("revision").GetString(),
            settings = new { symbols = new[] { "SPY" } }
        });
        using var putDocument = JsonDocument.Parse(await put.Content.ReadAsStringAsync());
        var id = putDocument.RootElement.GetProperty("id").GetString();
        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Alpha.cs");

        var stale = await Post(host, "/api/workspace/strategies/delete",
            new { path = "Alpha.cs", sourceHash = "deadbeef" });
        Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode);

        var deleted = await Post(host, "/api/workspace/strategies/delete",
            new { path = "Alpha.cs", sourceHash = hash });
        Assert.AreEqual(HttpStatusCode.OK, deleted.StatusCode, await deleted.Content.ReadAsStringAsync());
        using var deletedDocument = JsonDocument.Parse(await deleted.Content.ReadAsStringAsync());
        var trashId = deletedDocument.RootElement.GetProperty("trashId").GetString();

        Assert.IsFalse(File.Exists(Path.Combine(roots.Strategy, "Alpha.cs")));
        var gone = await host.Client.GetAsync("/api/editor/files/Alpha.cs");
        Assert.AreEqual(HttpStatusCode.NotFound, gone.StatusCode);

        var trash = await host.Client.GetAsync("/api/workspace/trash");
        using var trashDocument = JsonDocument.Parse(await trash.Content.ReadAsStringAsync());
        var entry = trashDocument.RootElement.GetProperty("entries").EnumerateArray().Single();
        Assert.AreEqual(trashId, entry.GetProperty("id").GetString());
        Assert.AreEqual("Alpha.cs", entry.GetProperty("path").GetString());
        Assert.IsTrue(entry.GetProperty("hasSettings").GetBoolean());

        var restored = await Post(host, "/api/workspace/trash/restore", new { id = trashId });
        Assert.AreEqual(HttpStatusCode.OK, restored.StatusCode, await restored.Content.ReadAsStringAsync());
        Assert.AreEqual(StrategyText, File.ReadAllText(Path.Combine(roots.Strategy, "Alpha.cs")));
        using var settings = await GetSettings(host, "Alpha.cs");
        Assert.AreEqual(id, settings.RootElement.GetProperty("id").GetString(), "the id survives delete+restore");
        using var emptyTrash = JsonDocument.Parse(
            await (await host.Client.GetAsync("/api/workspace/trash")).Content.ReadAsStringAsync());
        Assert.AreEqual(0, emptyTrash.RootElement.GetProperty("entries").GetArrayLength());

        // Deleting again and restoring over an existing different file is refused.
        var hash2 = await WorkspaceRunApiTests.SourceHashOf(host, "Alpha.cs");
        var deleted2 = await Post(host, "/api/workspace/strategies/delete",
            new { path = "Alpha.cs", sourceHash = hash2 });
        using var deleted2Document = JsonDocument.Parse(await deleted2.Content.ReadAsStringAsync());
        var trashId2 = deleted2Document.RootElement.GetProperty("trashId").GetString();
        File.WriteAllText(Path.Combine(roots.Strategy, "Alpha.cs"), "public class SomeoneElse { }\n");
        var conflict = await Post(host, "/api/workspace/trash/restore", new { id = trashId2 });
        Assert.AreEqual(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.AreEqual("public class SomeoneElse { }\n",
            File.ReadAllText(Path.Combine(roots.Strategy, "Alpha.cs")));
    }

    [Test]
    public async Task InterruptedDeleteIsRecoverableThroughTheApi()
    {
        var roots = BacktestTestSupport.NewScratch("ws-str-interrupted");
        File.WriteAllText(Path.Combine(roots.Strategy, "Alpha.cs"), StrategyText);
        await using var host = await StartFakeHost(roots);
        var files = host.Services.GetRequiredService<WorkspaceStrategyFiles>();
        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Alpha.cs");
        var calls = 0;
        files.FaultSeam = _ =>
        {
            calls++;
            return calls == 2;
        };

        var deleted = await Post(host, "/api/workspace/strategies/delete",
            new { path = "Alpha.cs", sourceHash = hash });
        Assert.AreEqual(HttpStatusCode.InternalServerError, deleted.StatusCode,
            "the injected failure surfaces; no file is lost");

        files.FaultSeam = null;
        var trash = await host.Client.GetAsync("/api/workspace/trash");
        using var trashDocument = JsonDocument.Parse(await trash.Content.ReadAsStringAsync());
        var entry = trashDocument.RootElement.GetProperty("entries").EnumerateArray().Single();
        var restored = await Post(host, "/api/workspace/trash/restore",
            new { id = entry.GetProperty("id").GetString() });
        Assert.AreEqual(HttpStatusCode.OK, restored.StatusCode, await restored.Content.ReadAsStringAsync());
        Assert.AreEqual(StrategyText, File.ReadAllText(Path.Combine(roots.Strategy, "Alpha.cs")));
    }

    [Test]
    public async Task RestoreFromRunWritesTheVerifiedSourceAndListsDifferingSharedFiles()
    {
        var roots = BacktestTestSupport.NewScratch("ws-str-restore-run");
        File.WriteAllText(Path.Combine(roots.Strategy, "Orig.cs"), StrategyText);
        Directory.CreateDirectory(Path.Combine(roots.Strategy, "shared"));
        File.WriteAllText(Path.Combine(roots.Strategy, "shared", "Helper.cs"), "public class Helper { }\n");
        await using var host = await StartRealCompileHost(roots);

        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Orig.cs");
        var run = await WorkspaceRunApiTests.PostRun(host, "Orig.cs", hash);
        Assert.AreEqual(HttpStatusCode.Accepted, run.StatusCode, await run.Content.ReadAsStringAsync());
        using var runDocument = JsonDocument.Parse(await run.Content.ReadAsStringAsync());
        var runId = runDocument.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, runId, 60);
        Assert.AreEqual(RunStatus.Completed, manifest.Status);

        // The shared file changes after the run.
        File.WriteAllText(Path.Combine(roots.Strategy, "shared", "Helper.cs"), "public class Helper { public int X = 2; }\n");

        var restored = await Post(host, "/api/workspace/strategies/restore-run",
            new { runId, path = "Restored.cs" });
        Assert.AreEqual(HttpStatusCode.Created, restored.StatusCode, await restored.Content.ReadAsStringAsync());
        Assert.AreEqual(StrategyText, File.ReadAllText(Path.Combine(roots.Strategy, "Restored.cs")));
        using var restoredDocument = JsonDocument.Parse(await restored.Content.ReadAsStringAsync());
        var differing = restoredDocument.RootElement.GetProperty("differingShared").EnumerateArray()
            .Select(item => item.GetString()).ToArray();
        Assert.That(differing, Is.EqualTo(new[] { "shared/Helper.cs" }));
        // shared/** itself was not changed by the restore.
        Assert.AreEqual("public class Helper { public int X = 2; }\n",
            File.ReadAllText(Path.Combine(roots.Strategy, "shared", "Helper.cs")));

        var existing = await Post(host, "/api/workspace/strategies/restore-run",
            new { runId, path = "Restored.cs" });
        Assert.AreEqual(HttpStatusCode.Conflict, existing.StatusCode);
        var unknown = await Post(host, "/api/workspace/strategies/restore-run",
            new { runId = "run-00000000-0000-000000000000", path = "Other.cs" });
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Test]
    public async Task TemplateCreateSetRunAndRestoreFromRun()
    {
        var roots = BacktestTestSupport.NewScratch("ws-str-flow");
        await using var host = await StartRealCompileHost(roots);

        var created = await Post(host, "/api/workspace/strategies/create", new { path = "Flow.cs" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());

        using var empty = await GetSettings(host, "Flow.cs");
        var put = await host.PutAsync("/api/workspace/settings?path=Flow.cs", new
        {
            baseRevision = empty.RootElement.GetProperty("revision").GetString(),
            settings = new
            {
                symbols = new[] { "SPY" },
                resolution = "Minute",
                startDate = "2013-10-07",
                endDate = "2013-10-11",
                startingCapital = 100000,
                parameters = new Dictionary<string, string> { ["Fast"] = "8" }
            }
        });
        Assert.AreEqual(HttpStatusCode.OK, put.StatusCode, await put.Content.ReadAsStringAsync());

        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Flow.cs");
        // The template opts in to wl-symbols and the sizer pair, so the request must carry a
        // symbol list and a valid sizer (the existing opt-in validation rules).
        var run = await WorkspaceRunApiTests.PostRun(host, "Flow.cs", hash, new BacktestSettings
        {
            Dataset = "local-lean",
            Symbols = new[] { "SPY" },
            Resolution = "Minute",
            Sizer = "Quantity",
            Parameters = new Dictionary<string, string> { ["Fast"] = "8" }
        });
        Assert.AreEqual(HttpStatusCode.Accepted, run.StatusCode, await run.Content.ReadAsStringAsync());
        using var runDocument = JsonDocument.Parse(await run.Content.ReadAsStringAsync());
        var runId = runDocument.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, runId, 60);
        Assert.AreEqual(RunStatus.Completed, manifest.Status,
            "failed: " + manifest.FailureCode + " " + manifest.FailureReason);
        Assert.AreEqual("8", manifest.Parameters["Fast"]);

        var restored = await Post(host, "/api/workspace/strategies/restore-run",
            new { runId, path = "FlowCopy.cs" });
        Assert.AreEqual(HttpStatusCode.Created, restored.StatusCode, await restored.Content.ReadAsStringAsync());
        Assert.AreEqual(File.ReadAllText(Path.Combine(roots.Strategy, "Flow.cs")),
            File.ReadAllText(Path.Combine(roots.Strategy, "FlowCopy.cs")));
    }

    private static async Task<JsonDocument> GetSettings(BacktestHostFixture host, string path)
    {
        var response = await host.Client.GetAsync("/api/workspace/settings?path=" + Uri.EscapeDataString(path));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }
}
