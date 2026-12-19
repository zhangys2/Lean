using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// POST /api/workspace/runs status codes and no-run guarantees with a fake dotnet: CSRF, path
/// refusal, source-changed before and during the compile, compile failure, zero and multiple
/// strategies, compile busy, another-run-active, and old manifests without the new fields.
/// </summary>
[TestFixture]
public class WorkspaceRunApiTests
{
    private const string GoodSource = "namespace WorkspaceStrategies;\n" +
        "public sealed class GoodStrategy\n{\n    public int Value() => 1;\n}\n";

    private static string Fixtures(BacktestRoots roots) => Path.Combine(roots.Lean, "fixtures");

    /// <summary>Adds the five run-reference assemblies beside the fixture launcher.</summary>
    internal static void AddRunReferences(BacktestRoots roots, bool real)
    {
        foreach (var name in new[]
                 {
                     "QuantConnect.Algorithm.WLStyle.dll", "QuantConnect.Algorithm.Framework.dll",
                     "QuantConnect.Algorithm.dll", "QuantConnect.Common.dll", "QuantConnect.Indicators.dll"
                 })
        {
            var target = Path.Combine(Fixtures(roots), name);
            if (File.Exists(target))
            {
                continue;
            }
            if (real)
            {
                File.Copy(Path.Combine(BacktestTestSupport.RepoRoot, "Launcher", "bin", "Release", name), target);
            }
            else
            {
                File.WriteAllBytes(target, new byte[] { 0 });
            }
        }
    }

    internal static string ScratchParent(BacktestRoots roots) =>
        Directory.GetParent(Path.TrimEndingDirectorySeparator(roots.Lean))!.FullName;

    internal static string WriteFakeDotnet(BacktestRoots roots, string body)
    {
        var path = Path.Combine(ScratchParent(roots), "fake-dotnet-" + Guid.NewGuid().ToString("N") + ".sh");
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                      UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        return path;
    }

    internal static Dictionary<string, string> EditorOverrides(BacktestRoots roots, string dotnetPath) => new()
    {
        ["Studio:Editor:DotnetPath"] = dotnetPath,
        ["Studio:Editor:BuildRoot"] = Path.Combine(ScratchParent(roots), "build"),
        ["Studio:Editor:TimeoutSeconds"] = "120"
    };

    internal static async Task<string> SourceHashOf(BacktestHostFixture host, string path)
    {
        var response = await host.Client.GetAsync("/api/editor/files/" + path);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("sourceHash").GetString()!;
    }

    internal static async Task<HttpResponseMessage> PostRun(BacktestHostFixture host, string path,
        string sourceHash, object settings = null)
    {
        return await host.PostAsync("/api/workspace/runs", new
        {
            path,
            sourceHash,
            settings = settings ?? new BacktestSettings { Dataset = "local-lean" }
        });
    }

    private static async Task<IReadOnlyList<string>> RunIds(BacktestHostFixture host)
    {
        var response = await host.Client.GetAsync("/api/runs");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.EnumerateArray().Select(item => item.GetProperty("id").GetString()!).ToArray();
    }

    [Test]
    public async Task PostWithoutCsrfIsRefused()
    {
        var roots = BacktestTestSupport.NewScratch("ws-csrf");
        AddRunReferences(roots, real: false);
        File.WriteAllText(Path.Combine(roots.Strategy, "Good.cs"), GoodSource);
        var dotnet = WriteFakeDotnet(roots, "exit 0");
        await using var host = await BacktestHostFixture.StartAsync(roots, EditorOverrides(roots, dotnet));

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/workspace/runs")
        {
            Content = JsonContent.Create(new { path = "Good.cs", sourceHash = "x", settings = new { } })
        };
        var response = await host.Client.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.IsEmpty(await RunIds(host), "no run may start without CSRF");
    }

    [Test]
    public async Task BadPathsAreRefusedBeforeAnyCompile()
    {
        var roots = BacktestTestSupport.NewScratch("ws-paths");
        AddRunReferences(roots, real: false);
        File.WriteAllText(Path.Combine(roots.Strategy, "Good.cs"), GoodSource);
        var marker = Path.Combine(ScratchParent(roots), "dotnet-launched");
        var dotnet = WriteFakeDotnet(roots, $"touch \"{marker}\"\nexit 0");
        await using var host = await BacktestHostFixture.StartAsync(roots, EditorOverrides(roots, dotnet));
        var hash = await SourceHashOf(host, "Good.cs");

        foreach (var path in new[] { "../escape.cs", "/absolute.cs", "sub/../../escape.cs", "Good.txt" })
        {
            var response = await PostRun(host, path, hash);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, path);
        }

        var missing = await PostRun(host, "nope.cs", hash);
        Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);

        var link = Path.Combine(roots.Strategy, "Link.cs");
        File.CreateSymbolicLink(link, Path.Combine(roots.Strategy, "Good.cs"));
        var linked = await PostRun(host, "Link.cs", hash);
        Assert.AreEqual(HttpStatusCode.BadRequest, linked.StatusCode, "symlinked sources are refused");

        Assert.IsFalse(File.Exists(marker), "no compile may start for a refused path");
        Assert.IsEmpty(await RunIds(host));
    }

    [Test]
    public async Task SourceChangeBeforeCompileGives409AndNoRun()
    {
        var roots = BacktestTestSupport.NewScratch("ws-stale-pre");
        AddRunReferences(roots, real: false);
        File.WriteAllText(Path.Combine(roots.Strategy, "Good.cs"), GoodSource);
        var marker = Path.Combine(ScratchParent(roots), "dotnet-launched");
        var dotnet = WriteFakeDotnet(roots, $"touch \"{marker}\"\nexit 0");
        await using var host = await BacktestHostFixture.StartAsync(roots, EditorOverrides(roots, dotnet));

        var response = await PostRun(host, "Good.cs", "deadbeef");

        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("source-changed", document.RootElement.GetProperty("error").GetString());
        Assert.IsFalse(File.Exists(marker), "the compile must not start on a hash mismatch");
        Assert.IsEmpty(await RunIds(host), "no run folder may be created");
    }

    [Test]
    public async Task SourceChangeDuringCompileGives409AndNoRun()
    {
        var roots = BacktestTestSupport.NewScratch("ws-stale-mid");
        AddRunReferences(roots, real: false);
        var file = Path.Combine(roots.Strategy, "Good.cs");
        File.WriteAllText(file, GoodSource);
        var dotnet = WriteFakeDotnet(roots, "sleep 3\nexit 0");
        await using var host = await BacktestHostFixture.StartAsync(roots, EditorOverrides(roots, dotnet));
        var hash = await SourceHashOf(host, "Good.cs");

        var pending = PostRun(host, "Good.cs", hash);
        await Task.Delay(400);
        File.WriteAllText(file, GoodSource + "// changed during compile\n");
        var response = await pending;

        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("source-changed", document.RootElement.GetProperty("error").GetString());
        Assert.IsEmpty(await RunIds(host), "no run folder may be created");
    }

    [Test]
    public async Task CompileErrorGives422WithDiagnosticsAndNoRun()
    {
        var roots = BacktestTestSupport.NewScratch("ws-compile-error");
        AddRunReferences(roots, real: false);
        File.WriteAllText(Path.Combine(roots.Strategy, "Good.cs"), GoodSource);
        var dotnet = WriteFakeDotnet(roots,
            "PROJECT=\"$2\"\n" +
            "DIR=$(dirname \"$PROJECT\")\n" +
            "echo \"$DIR/src/Good.cs(3,5): error CS1002: ; expected [$PROJECT]\"\n" +
            "echo 'Build FAILED.'\n" +
            "exit 1");
        await using var host = await BacktestHostFixture.StartAsync(roots, EditorOverrides(roots, dotnet));
        var hash = await SourceHashOf(host, "Good.cs");

        var response = await PostRun(host, "Good.cs", hash);

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("compile-failed", document.RootElement.GetProperty("error").GetString());
        var diagnostics = document.RootElement.GetProperty("diagnostics");
        Assert.IsTrue(diagnostics.EnumerateArray().Any(item =>
            item.GetProperty("code").GetString() == "CS1002"), "the existing diagnostic shape is returned");
        Assert.IsEmpty(await RunIds(host), "no run folder may be created");
    }

    [Test]
    public async Task ZeroStrategiesGives422AndNoRun()
    {
        var roots = BacktestTestSupport.NewScratch("ws-zero");
        AddRunReferences(roots, real: false);
        File.WriteAllText(Path.Combine(roots.Strategy, "Good.cs"), GoodSource);
        // The engine assembly next to the launcher contains no runnable strategy type.
        var fixture = Path.Combine(Fixtures(roots), "QuantConnect.Algorithm.WLStyle.dll");
        var dotnet = WriteFakeDotnet(roots, OutputCopyScript(fixture));
        await using var host = await BacktestHostFixture.StartAsync(roots, EditorOverrides(roots, dotnet));
        var hash = await SourceHashOf(host, "Good.cs");

        var response = await PostRun(host, "Good.cs", hash);

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("compile-failed", document.RootElement.GetProperty("error").GetString());
        Assert.IsTrue(document.RootElement.GetProperty("diagnostics").EnumerateArray().Any(item =>
            item.GetProperty("code").GetString() == "STUDIO005"));
        Assert.IsEmpty(await RunIds(host), "no run folder may be created");
    }

    [Test]
    public async Task TwoStrategiesGive422AndNoRun()
    {
        var roots = BacktestTestSupport.NewScratch("ws-two");
        AddRunReferences(roots, real: false);
        File.WriteAllText(Path.Combine(roots.Strategy, "Good.cs"), GoodSource);
        // The configured catalog build contains many runnable strategy types.
        var fixture = Path.Combine(Fixtures(roots), "QuantConnect.Algorithm.CSharp.dll");
        var dotnet = WriteFakeDotnet(roots, OutputCopyScript(fixture));
        await using var host = await BacktestHostFixture.StartAsync(roots, EditorOverrides(roots, dotnet));
        var hash = await SourceHashOf(host, "Good.cs");

        var response = await PostRun(host, "Good.cs", hash);

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(document.RootElement.GetProperty("diagnostics").EnumerateArray().Any(item =>
            item.GetProperty("code").GetString() == "STUDIO006"));
        Assert.IsEmpty(await RunIds(host), "no run folder may be created");
    }

    private static string OutputCopyScript(string fixtureDll) =>
        "PROJECT=\"$2\"\n" +
        "DIR=$(dirname \"$PROJECT\")\n" +
        "mkdir -p \"$DIR/bin/Release\"\n" +
        $"cp \"{fixtureDll}\" \"$DIR/bin/Release/WLStyle.Workspace.Strategy.dll\"\n" +
        "printf 'pdb' > \"$DIR/bin/Release/WLStyle.Workspace.Strategy.pdb\"\n" +
        "exit 0";

    [Test]
    public async Task CompileBusyGives429()
    {
        var roots = BacktestTestSupport.NewScratch("ws-busy");
        AddRunReferences(roots, real: false);
        File.WriteAllText(Path.Combine(roots.Strategy, "Good.cs"), GoodSource);
        var dotnet = WriteFakeDotnet(roots, "sleep 5\nexit 0");
        await using var host = await BacktestHostFixture.StartAsync(roots, EditorOverrides(roots, dotnet));
        var hash = await SourceHashOf(host, "Good.cs");

        var first = PostRun(host, "Good.cs", hash);
        await Task.Delay(500);
        var second = await PostRun(host, "Good.cs", hash);

        Assert.AreEqual(HttpStatusCode.TooManyRequests, second.StatusCode);
        await first; // the sleeping compile finishes on its own (422: no output produced)
        Assert.IsEmpty(await RunIds(host));
    }

    [Test]
    public async Task AnotherRunActiveIsRefusedBeforeCompiling()
    {
        var roots = BacktestTestSupport.NewScratch("ws-active");
        AddRunReferences(roots, real: false);
        File.WriteAllText(Path.Combine(roots.Strategy, "Good.cs"), GoodSource);
        var marker = Path.Combine(ScratchParent(roots), "dotnet-launched");
        var dotnet = WriteFakeDotnet(roots, $"touch \"{marker}\"\nexit 0");
        var overrides = EditorOverrides(roots, dotnet);
        overrides["Studio:Backtests:LauncherAssembly"] = "fixtures/hang-launcher.py";
        await using var host = await BacktestHostFixture.StartAsync(roots, overrides);

        var started = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
        Assert.AreEqual(HttpStatusCode.Accepted, started.StatusCode);
        using var startedDocument = JsonDocument.Parse(await started.Content.ReadAsStringAsync());
        var activeId = startedDocument.RootElement.GetProperty("id").GetString()!;

        var hash = await SourceHashOf(host, "Good.cs");
        var response = await PostRun(host, "Good.cs", hash);

        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("another-run-active", document.RootElement.GetProperty("error").GetString());
        Assert.IsFalse(File.Exists(marker), "the compile must not start while a run is active");

        var cancel = await host.PostAsync($"/api/runs/{activeId}/cancel", new { });
        Assert.AreEqual(HttpStatusCode.Accepted, cancel.StatusCode);
        await BacktestTestSupport.WaitForTerminal(host, activeId, 30);
    }

    [Test]
    public async Task OldManifestWithoutTheNewFieldsStillLoadsAndShowsAsBefore()
    {
        var roots = BacktestTestSupport.NewScratch("ws-old-manifest");
        AddRunReferences(roots, real: false);
        var dotnet = WriteFakeDotnet(roots, "exit 0");
        await using var host = await BacktestHostFixture.StartAsync(roots, EditorOverrides(roots, dotnet));

        // A built-in run through the unchanged endpoint writes a manifest with no workspace fields.
        var started = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
        Assert.AreEqual(HttpStatusCode.Accepted, started.StatusCode);
        using var startedDocument = JsonDocument.Parse(await started.Content.ReadAsStringAsync());
        var id = startedDocument.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 30);
        Assert.AreEqual(RunStatus.Completed, manifest.Status);

        var manifestPath = Path.Combine(roots.Results, id, "manifest.json");
        using (var document = JsonDocument.Parse(File.ReadAllText(manifestPath)))
        {
            // Absent (pre-change manifests) or explicit null: either way no workspace record.
            Assert.IsTrue(!document.RootElement.TryGetProperty("workspaceSource", out var record)
                          || record.ValueKind == JsonValueKind.Null,
                "a built-in run manifest carries no workspace source record");
        }

        var view = await host.Client.GetAsync($"/api/runs/{id}");
        Assert.AreEqual(HttpStatusCode.OK, view.StatusCode);
        using var viewDocument = JsonDocument.Parse(await view.Content.ReadAsStringAsync());
        Assert.AreEqual(BacktestTestSupport.Strategy, viewDocument.RootElement.GetProperty("strategy").GetString());
        Assert.AreEqual("unavailable", viewDocument.RootElement.GetProperty("sourceRevision").GetString());

        var source = await host.Client.GetAsync($"/api/runs/{id}/source");
        Assert.AreEqual(HttpStatusCode.NotFound, source.StatusCode);
        using var sourceDocument = JsonDocument.Parse(await source.Content.ReadAsStringAsync());
        Assert.AreEqual("source-unavailable", sourceDocument.RootElement.GetProperty("error").GetString());

        var unknown = await host.Client.GetAsync("/api/runs/run-00000000-0000/source");
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);

        // A pre-change manifest has no workspaceSource property at all: remove the key the new
        // writer emitted and re-read the run view and History.
        var node = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        node.Remove("workspaceSource");
        File.WriteAllText(manifestPath, node.ToJsonString());

        var viewAfter = await host.Client.GetAsync($"/api/runs/{id}");
        Assert.AreEqual(HttpStatusCode.OK, viewAfter.StatusCode);
        using var viewAfterDocument = JsonDocument.Parse(await viewAfter.Content.ReadAsStringAsync());
        Assert.AreEqual(BacktestTestSupport.Strategy, viewAfterDocument.RootElement.GetProperty("strategy").GetString());
        Assert.AreEqual("unavailable", viewAfterDocument.RootElement.GetProperty("sourceRevision").GetString());

        var history = await host.Client.GetAsync("/api/history");
        Assert.AreEqual(HttpStatusCode.OK, history.StatusCode);
        using var historyDocument = JsonDocument.Parse(await history.Content.ReadAsStringAsync());
        var row = historyDocument.RootElement.EnumerateArray()
            .First(item => item.GetProperty("id").GetString() == id);
        Assert.AreEqual(JsonValueKind.Null, row.GetProperty("sourceHash").ValueKind,
            "a manifest without the property records no source hash");
        Assert.AreEqual("not recorded by source", row.GetProperty("sourceHashReason").GetString());
    }

    [Test]
    public async Task CancelledCompileSurfacesCancellationAndStartsNoRun()
    {
        var roots = BacktestTestSupport.NewScratch("ws-cancelled-compile");
        AddRunReferences(roots, real: false);
        File.WriteAllText(Path.Combine(roots.Strategy, "Good.cs"), GoodSource);
        var dotnet = WriteFakeDotnet(roots, "sleep 30\nexit 0");
        await using var host = await BacktestHostFixture.StartAsync(roots, EditorOverrides(roots, dotnet));
        var service = host.Services.GetRequiredService<WorkspaceRunService>();
        var coordinator = host.Services.GetRequiredService<RunCoordinator>();
        var hash = await SourceHashOf(host, "Good.cs");
        using var cancellation = new CancellationTokenSource();

        var pending = service.StartAsync(new WorkspaceRunRequest
        {
            Path = "Good.cs",
            SourceHash = hash,
            Settings = new BacktestSettings { Dataset = "local-lean" }
        }, cancellation.Token);
        await Task.Delay(400);
        cancellation.Cancel();

        Assert.CatchAsync<OperationCanceledException>(async () => await pending,
            "a cancelled compile surfaces cancellation, not a 422 compile-failed");
        Assert.IsEmpty(await RunIds(host), "no run folder may be created");
        Assert.IsFalse(coordinator.HasActiveRun, "the admission slot stays free");
    }

    [Test]
    public async Task DisconnectAfterCompileBeforeAdmissionStartsNoRun()
    {
        var roots = BacktestTestSupport.NewScratch("ws-cancel-admission");
        AddRunReferences(roots, real: false);
        var dotnet = WriteFakeDotnet(roots, "exit 0");
        await using var host = await BacktestHostFixture.StartAsync(roots, EditorOverrides(roots, dotnet));
        var coordinator = host.Services.GetRequiredService<RunCoordinator>();

        var assemblyPath = Path.Combine(roots.Lean, "fixtures", "QuantConnect.Algorithm.CSharp.dll");
        var pdbPath = Path.ChangeExtension(assemblyPath, ".pdb");
        Assume.That(File.Exists(assemblyPath) && File.Exists(pdbPath), "Release fixtures not built");
        var assembly = File.ReadAllBytes(assemblyPath);
        var descriptor = coordinator.Catalog.DescribeFromBytes(assembly, BacktestTestSupport.Strategy);
        Assume.That(descriptor is { Runnable: true }, "the fixture engine contract is not available");

        var settings = new BacktestSettings
        {
            Strategy = BacktestTestSupport.Strategy,
            Dataset = "local-lean",
            Symbols = new[] { "SPY" },
            Resolution = "Minute",
            StartDate = "2013-10-07",
            EndDate = "2013-10-08",
            StartingCapital = 100000m,
            MarginFactor = 1m,
            Sizer = "Quantity",
            CommissionPerShare = 0m,
            SlippagePercent = 0m
        };
        var build = new WorkspaceBuild(
            "Strategy.cs",
            "aggregate",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["Strategy.cs"] = "hash" },
            new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["Strategy.cs"] = new byte[] { 1, 2, 3 } },
            assembly,
            File.ReadAllBytes(pdbPath));

        // The client disconnects in the window after the compile and before admission.
        using var cancellation = new CancellationTokenSource();
        coordinator.Gate = name =>
        {
            if (name == "admit")
            {
                cancellation.Cancel();
            }
            return Task.CompletedTask;
        };
        try
        {
            Assert.CatchAsync<OperationCanceledException>(async () =>
                    await coordinator.StartWorkspaceAsync(settings, descriptor!, build, cancellation.Token),
                "a disconnect before admission starts no run");
        }
        finally
        {
            coordinator.Gate = null;
        }

        Assert.IsEmpty(await RunIds(host), "no run folder may be created");
        Assert.IsFalse(coordinator.HasActiveRun, "the admission slot stays free");
    }

    [Test]
    public async Task RunRefusesRenamePendingPathsWith409()
    {
        // While a rename record that could not be finished is on disk, POST /api/workspace/runs
        // answers 409 rename-pending for its two paths and starts no run — a half-moved strategy
        // is never compiled or admitted.
        var roots = BacktestTestSupport.NewScratch("ws-run-rename-pending");
        AddRunReferences(roots, real: false);
        File.WriteAllText(Path.Combine(roots.Strategy, "A.cs"), "public class A { }\n");
        // A record whose source hash matches the real file, so a finish attempt gets as far as
        // the move; the target directory is not writable, so the move fails and the record stays.
        string hash;
        using (var sha = System.Security.Cryptography.SHA256.Create())
        {
            hash = Convert.ToHexString(sha.ComputeHash(
                File.ReadAllBytes(Path.Combine(roots.Strategy, "A.cs")))).ToLowerInvariant();
        }
        var studio = Path.Combine(roots.Strategy, ".studio");
        Directory.CreateDirectory(studio);
        File.WriteAllText(Path.Combine(studio, "rename.json"),
            "{\"from\":\"A.cs\",\"to\":\"sub/B.cs\",\"sourceHash\":\"" + hash +
            "\",\"settingsHash\":null}");
        var sub = Path.Combine(roots.Strategy, "sub");
        Directory.CreateDirectory(sub);
        var mode = File.GetUnixFileMode(sub);
#pragma warning disable CA1416 // tests run on the Linux box only
        File.SetUnixFileMode(sub, UnixFileMode.UserRead | UnixFileMode.UserExecute);
#pragma warning restore CA1416
        try
        {
            var dotnet = WriteFakeDotnet(roots, "exit 0");
            await using var host = await BacktestHostFixture.StartAsync(roots, EditorOverrides(roots, dotnet));
            foreach (var path in new[] { "A.cs", "sub/B.cs" })
            {
                var response = await PostRun(host, path, hash,
                    new BacktestSettings { Dataset = "local-lean" });
                Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode,
                    path + ": " + await response.Content.ReadAsStringAsync());
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Assert.AreEqual("rename-pending", body.RootElement.GetProperty("error").GetString());
            }
            Assert.IsEmpty(await RunIds(host), "no run folder may be created for a pending path");
        }
        finally
        {
#pragma warning disable CA1416 // tests run on the Linux box only
            File.SetUnixFileMode(sub, mode);
#pragma warning restore CA1416
        }

        // Recovery: once the obstacle is gone the next operation finishes the rename, so the old
        // path is a 404 (the file moved) rather than a 409.
        var recoveredDotnet = WriteFakeDotnet(roots, "exit 0");
        await using (var host = await BacktestHostFixture.StartAsync(roots,
            EditorOverrides(roots, recoveredDotnet)))
        {
            var response = await PostRun(host, "A.cs", hash, new BacktestSettings { Dataset = "local-lean" });
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode,
                await response.Content.ReadAsStringAsync());
            Assert.IsTrue(File.Exists(Path.Combine(sub, "B.cs")), "the finish moved the source");
            Assert.IsEmpty(await RunIds(host), "no run folder may be created");
        }
    }

    /// <summary>A host that really compiles workspace sources (real dotnet, real references) and
    /// runs them through the fixture launcher, which completes every run.</summary>
    private static async Task<BacktestHostFixture> StartRealCompileHost(BacktestRoots roots)
    {
        AddRunReferences(roots, real: true);
        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet");
        var dotnet = Path.Combine(dotnetRoot, "dotnet");
        if (!File.Exists(dotnet))
        {
            Assert.Inconclusive("real dotnet not found: " + dotnet);
        }
        var overrides = EditorOverrides(roots, dotnet);
        overrides["Studio:Editor:TimeoutSeconds"] = "300";
        return await BacktestHostFixture.StartAsync(roots, overrides);
    }

    [Test]
    public async Task RunsAreListedByStrategyIdWithRecordedHashesAndSettingsAndSurviveARename()
    {
        var roots = BacktestTestSupport.NewScratch("ws-runs-by-id");
        await using var host = await StartRealCompileHost(roots);

        // A template strategy (opts in to symbols and the sizer pair) created through the API.
        var created = await host.PostAsync("/api/workspace/strategies/create", new { path = "TemplateSma.cs" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var hash = await SourceHashOf(host, "TemplateSma.cs");
        var started = await PostRun(host, "TemplateSma.cs", hash, new BacktestSettings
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

        // The run created the strategy id on first need.
        var settingsResponse = await host.Client.GetAsync("/api/workspace/settings?path=TemplateSma.cs");
        Assert.AreEqual(HttpStatusCode.OK, settingsResponse.StatusCode);
        using var settingsDocument = JsonDocument.Parse(await settingsResponse.Content.ReadAsStringAsync());
        var strategyId = settingsDocument.RootElement.GetProperty("id").GetString()!;
        Assert.IsFalse(string.IsNullOrEmpty(strategyId));

        // The runs of that id are listed with the recorded hashes and settings.
        var list = await host.Client.GetAsync("/api/workspace/runs?strategyId=" + strategyId);
        Assert.AreEqual(HttpStatusCode.OK, list.StatusCode, await list.Content.ReadAsStringAsync());
        using var listDocument = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        var runs = listDocument.RootElement.GetProperty("runs");
        Assert.AreEqual(1, runs.GetArrayLength());
        var row = runs[0];
        Assert.AreEqual(runId, row.GetProperty("id").GetString());
        Assert.AreEqual("completed", row.GetProperty("status").GetString());
        Assert.AreEqual("TemplateSma.cs", row.GetProperty("workspacePath").GetString());
        Assert.AreEqual(hash, row.GetProperty("fileHashes").GetProperty("TemplateSma.cs").GetString());
        Assert.AreEqual(64, row.GetProperty("aggregateHash").GetString()!.Length);
        var runSettings = row.GetProperty("settings");
        Assert.AreEqual("SPY", runSettings.GetProperty("symbols")[0].GetString());
        Assert.AreEqual("Quantity", runSettings.GetProperty("sizer").GetString());
        // The chart capture the server defaulted for the run's own symbols is recorded.
        var capture = row.GetProperty("chartCapture");
        Assert.IsTrue(capture.GetProperty("enabled").GetBoolean());
        Assert.AreEqual("SPY", capture.GetProperty("symbols")[0].GetString());

        // Bad and unknown ids.
        var bad = await host.Client.GetAsync("/api/workspace/runs?strategyId=not-an-id");
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);
        var unknown = await host.Client.GetAsync("/api/workspace/runs?strategyId=" + new string('a', 32));
        Assert.AreEqual(HttpStatusCode.OK, unknown.StatusCode);
        using var unknownDocument = JsonDocument.Parse(await unknown.Content.ReadAsStringAsync());
        Assert.AreEqual(0, unknownDocument.RootElement.GetProperty("runs").GetArrayLength());

        // A rename keeps the id, so the runs stay findable under the new path.
        var renamed = await host.PostAsync("/api/workspace/strategies/rename",
            new { path = "TemplateSma.cs", newPath = "Moved.cs", sourceHash = hash });
        Assert.AreEqual(HttpStatusCode.OK, renamed.StatusCode, await renamed.Content.ReadAsStringAsync());
        var movedSettings = await host.Client.GetAsync("/api/workspace/settings?path=Moved.cs");
        using var movedDocument = JsonDocument.Parse(await movedSettings.Content.ReadAsStringAsync());
        Assert.AreEqual(strategyId, movedDocument.RootElement.GetProperty("id").GetString());
        var afterRename = await host.Client.GetAsync("/api/workspace/runs?strategyId=" + strategyId);
        using var afterDocument = JsonDocument.Parse(await afterRename.Content.ReadAsStringAsync());
        Assert.AreEqual(1, afterDocument.RootElement.GetProperty("runs").GetArrayLength(),
            "the run is still found by the strategy id after the rename");
        Assert.AreEqual("TemplateSma.cs",
            afterDocument.RootElement.GetProperty("runs")[0].GetProperty("workspacePath").GetString(),
            "the run keeps the path it recorded at run time");
    }

    /// <summary>
    /// Every workspace run carries the reserved scorecard switch: the Lean config of the run holds
    /// wl-scorecard=true (the engine turns the opt-in ScoreCard on with default options unless the
    /// strategy enabled it itself), the manifest records it as passed, a request-supplied value is
    /// refused before any run exists, and a strategy declaring a knob of that name is refused.
    /// </summary>
    [Test]
    public async Task WorkspaceRunsSendTheReservedScoreCardSwitchAndRefuseUserValues()
    {
        var roots = BacktestTestSupport.NewScratch("ws-scorecard-switch");
        await using var host = await StartRealCompileHost(roots);

        var created = await host.PostAsync("/api/workspace/strategies/create", new { path = "TemplateSma.cs" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var hash = await SourceHashOf(host, "TemplateSma.cs");

        // A request-supplied value for the reserved key is refused before any run exists.
        var refused = await PostRun(host, "TemplateSma.cs", hash, new BacktestSettings
        {
            Dataset = "local-lean",
            Symbols = new[] { "SPY" },
            Sizer = "Quantity",
            Parameters = new Dictionary<string, string> { ["wl-scorecard"] = "false" }
        });
        Assert.AreEqual(HttpStatusCode.BadRequest, refused.StatusCode,
            await refused.Content.ReadAsStringAsync());
        using var refusedDocument = JsonDocument.Parse(await refused.Content.ReadAsStringAsync());
        Assert.IsTrue(refusedDocument.RootElement.GetProperty("errors").EnumerateArray().Any(item =>
            item.GetProperty("field").GetString() == "parameters"
            && item.GetProperty("message").GetString()!.Contains("reserved", StringComparison.Ordinal)),
            "the reserved key is refused with its own message");
        Assert.IsEmpty(await RunIds(host), "no run may start with a user-supplied reserved key");

        // The admitted run carries the switch in its config and records it as passed.
        var started = await PostRun(host, "TemplateSma.cs", hash, new BacktestSettings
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
        // The API projection filters the passed parameters to the setting keys, so read the
        // on-disk manifest for the recorded switch.
        using var manifestDocument = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(roots.Results, runId, "manifest.json")));
        Assert.AreEqual("true", manifestDocument.RootElement.GetProperty("passedParameters")
                .GetProperty(SettingKeys.ScoreCard).GetString(),
            "the manifest records the switch among the passed parameters");
        using var config = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(roots.Results, runId, "config", "lean.json")));
        Assert.AreEqual("true", config.RootElement.GetProperty("parameters")
                .GetProperty(SettingKeys.ScoreCard).GetString(),
            "the Lean config of a workspace run carries the switch");

        // A strategy declaring a knob of the reserved name is refused with a clear error, not a
        // confusing engine type-parse failure.
        File.WriteAllText(Path.Combine(roots.Strategy, "Knob.cs"),
            "using QuantConnect;\n" +
            "using QuantConnect.Algorithm.WLStyle;\n" +
            "using QuantConnect.Data;\n" +
            "namespace WorkspaceStrategies\n" +
            "{\n" +
            "    public sealed class KnobStrategy : WLStrategyBase\n" +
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
            "            var knob = AddParameter(\"wl-scorecard\", 1, 0, 2, 1);\n" +
            "        }\n" +
            "        protected override void Execute(BarHistory bars, int idx)\n" +
            "        {\n" +
            "        }\n" +
            "    }\n" +
            "}\n");
        var knobHash = await SourceHashOf(host, "Knob.cs");
        var knob = await PostRun(host, "Knob.cs", knobHash, new BacktestSettings { Dataset = "local-lean" });
        Assert.AreEqual(HttpStatusCode.BadRequest, knob.StatusCode, await knob.Content.ReadAsStringAsync());
        using var knobDocument = JsonDocument.Parse(await knob.Content.ReadAsStringAsync());
        Assert.IsTrue(knobDocument.RootElement.GetProperty("errors").EnumerateArray().Any(item =>
            item.GetProperty("message").GetString()!.Contains("reserved", StringComparison.Ordinal)),
            "a strategy knob of the reserved name is refused with a clear error");
    }

    /// <summary>
    /// GET /api/workspace/runs?path= lists a strategy's runs by the workspace path they recorded,
    /// for a strategy whose settings file is corrupt (its id is unreadable, so the id listing
    /// cannot find them). Bad paths are 400, a missing source 404, a rename-pending path 409.
    /// </summary>
    [Test]
    public async Task RunsAreListedByPathWhenTheSettingsFileIsCorrupt()
    {
        var roots = BacktestTestSupport.NewScratch("ws-runs-by-path");
        await using var host = await StartRealCompileHost(roots);

        var created = await host.PostAsync("/api/workspace/strategies/create", new { path = "TemplateSma.cs" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var hash = await SourceHashOf(host, "TemplateSma.cs");
        var started = await PostRun(host, "TemplateSma.cs", hash, new BacktestSettings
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

        // Corrupt the settings file: the id is unreadable and the settings GET answers 422.
        var settingsFile = Path.Combine(roots.Strategy, ".studio", "strategies", "TemplateSma.cs.json");
        Assert.IsTrue(File.Exists(settingsFile), "the run created the settings file with the id");
        File.WriteAllText(settingsFile, "{ this is not json");
        var settings = await host.Client.GetAsync("/api/workspace/settings?path=TemplateSma.cs");
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, settings.StatusCode);

        // The runs are still found, by the path they recorded.
        var list = await host.Client.GetAsync("/api/workspace/runs?path=TemplateSma.cs");
        Assert.AreEqual(HttpStatusCode.OK, list.StatusCode, await list.Content.ReadAsStringAsync());
        using var listDocument = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        var runs = listDocument.RootElement.GetProperty("runs");
        Assert.AreEqual(1, runs.GetArrayLength());
        Assert.AreEqual(runId, runs[0].GetProperty("id").GetString());
        Assert.AreEqual("TemplateSma.cs", runs[0].GetProperty("workspacePath").GetString());

        // An unrelated path lists nothing; bad and missing paths are client errors.
        var other = await host.Client.GetAsync("/api/workspace/runs?path=Other.cs");
        Assert.AreEqual(HttpStatusCode.NotFound, other.StatusCode, "the source does not exist");
        File.WriteAllText(Path.Combine(roots.Strategy, "Other.cs"), "public class Other { }\n");
        var empty = await host.Client.GetAsync("/api/workspace/runs?path=Other.cs");
        Assert.AreEqual(HttpStatusCode.OK, empty.StatusCode);
        using var emptyDocument = JsonDocument.Parse(await empty.Content.ReadAsStringAsync());
        Assert.AreEqual(0, emptyDocument.RootElement.GetProperty("runs").GetArrayLength());
        var bad = await host.Client.GetAsync("/api/workspace/runs?path=../escape.cs");
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    /// <summary>A minimal WLStrategyBase strategy that declares no Studio capabilities.</summary>
    private const string PlainStrategySource = "using QuantConnect;\n" +
        "using QuantConnect.Algorithm.WLStyle;\n" +
        "using QuantConnect.Data;\n" +
        "\n" +
        "namespace WorkspaceStrategies\n" +
        "{\n" +
        "    public sealed class PlainStrategy : WLStrategyBase\n" +
        "    {\n" +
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
        "        }\n" +
        "\n" +
        "        protected override void Execute(BarHistory bars, int idx)\n" +
        "        {\n" +
        "        }\n" +
        "    }\n" +
        "}\n";

    /// <summary>
    /// The run listing names the symbols left out of chart capture and why: beyond the limit of 8
    /// for a run with more valid tickers than the budget, and not accepted by the engine's ticker
    /// grammar for a symbol that passed the request grammar but not the engine's even after
    /// normalization. A lower-case ticker the run trades (spy) is captured as SPY, because capture
    /// normalizes symbols the way the run does. A run with no symbols says none were chosen.
    /// </summary>
    [Test]
    public async Task RunListingNamesTheSymbolsLeftOutOfChartCaptureAndWhy()
    {
        var roots = BacktestTestSupport.NewScratch("ws-capture-left-out");
        await using var host = await StartRealCompileHost(roots);

        // Ten valid uppercase tickers: the capture default keeps the first 8.
        var created = await host.PostAsync("/api/workspace/strategies/create", new { path = "TemplateSma.cs" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var hash = await SourceHashOf(host, "TemplateSma.cs");
        var symbols = new[] { "SPY", "QQQ", "IWM", "AAPL", "MSFT", "AMZN", "NVDA", "TSLA", "META", "GOOG" };
        var started = await PostRun(host, "TemplateSma.cs", hash, new BacktestSettings
        {
            Dataset = "local-lean",
            Symbols = symbols,
            Sizer = "Quantity"
        });
        Assert.AreEqual(HttpStatusCode.Accepted, started.StatusCode, await started.Content.ReadAsStringAsync());
        using var startedDocument = JsonDocument.Parse(await started.Content.ReadAsStringAsync());
        var runId = startedDocument.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, runId, 120);
        Assert.AreEqual(RunStatus.Completed, manifest.Status,
            "run failed: " + manifest.FailureCode + " " + manifest.FailureReason);

        var settingsResponse = await host.Client.GetAsync("/api/workspace/settings?path=TemplateSma.cs");
        using var settingsDocument = JsonDocument.Parse(await settingsResponse.Content.ReadAsStringAsync());
        var strategyId = settingsDocument.RootElement.GetProperty("id").GetString()!;
        var list = await host.Client.GetAsync("/api/workspace/runs?strategyId=" + strategyId);
        using var listDocument = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        var capture = listDocument.RootElement.GetProperty("runs")[0].GetProperty("chartCapture");
        Assert.IsTrue(capture.GetProperty("enabled").GetBoolean());
        Assert.AreEqual(8, capture.GetProperty("symbols").GetArrayLength(), "the first 8 are captured");
        var leftOut = capture.GetProperty("leftOut").EnumerateArray().ToArray();
        Assert.AreEqual(2, leftOut.Length, "two symbols are named as left out");
        Assert.AreEqual("META", leftOut[0].GetProperty("symbol").GetString());
        Assert.AreEqual("GOOG", leftOut[1].GetProperty("symbol").GetString());
        foreach (var entry in leftOut)
        {
            StringAssert.Contains("limit of 8", entry.GetProperty("reason").GetString());
        }

        // A strategy without the wl-symbols declaration: a lower-case ticker passes the request
        // grammar and the run trades it (the run normalizes symbols the same way), so capture
        // normalizes it too and SPY is captured.
        File.WriteAllText(Path.Combine(roots.Strategy, "Plain.cs"), PlainStrategySource);
        var plainHash = await SourceHashOf(host, "Plain.cs");
        var plainStarted = await PostRun(host, "Plain.cs", plainHash, new BacktestSettings
        {
            Dataset = "local-lean",
            Symbols = new[] { "spy" }
        });
        Assert.AreEqual(HttpStatusCode.Accepted, plainStarted.StatusCode,
            await plainStarted.Content.ReadAsStringAsync());
        using var plainStartedDocument = JsonDocument.Parse(await plainStarted.Content.ReadAsStringAsync());
        var plainId = plainStartedDocument.RootElement.GetProperty("id").GetString()!;
        var plainManifest = await BacktestTestSupport.WaitForTerminal(host, plainId, 120);
        Assert.AreEqual(RunStatus.Completed, plainManifest.Status,
            "run failed: " + plainManifest.FailureCode + " " + plainManifest.FailureReason);
        var plainList = await host.Client.GetAsync("/api/workspace/runs?path=Plain.cs");
        using var plainListDocument = JsonDocument.Parse(await plainList.Content.ReadAsStringAsync());
        var plainCapture = plainListDocument.RootElement.GetProperty("runs")[0].GetProperty("chartCapture");
        Assert.IsTrue(plainCapture.GetProperty("enabled").GetBoolean(),
            "the lower-case ticker the run trades is captured, normalized to SPY");
        Assert.AreEqual("SPY", plainCapture.GetProperty("symbols")[0].GetString());
        Assert.AreEqual(0, plainCapture.GetProperty("leftOut").GetArrayLength(),
            "nothing is left out when the only symbol was captured");
        Assert.AreEqual(JsonValueKind.Null, plainCapture.GetProperty("offReason").ValueKind);
    }

    [Test]
    public async Task SourceStateReturnsTheCurrentScopedHashesForTheOutdatedComparison()
    {
        var roots = BacktestTestSupport.NewScratch("ws-source-state");
        AddRunReferences(roots, real: false);
        File.WriteAllText(Path.Combine(roots.Strategy, "Alpha.cs"), "public class Alpha { }\n");
        Directory.CreateDirectory(Path.Combine(roots.Strategy, "shared"));
        File.WriteAllText(Path.Combine(roots.Strategy, "shared", "Helper.cs"), "public class Helper { }\n");
        File.WriteAllText(Path.Combine(roots.Strategy, "Other.cs"), "public class Other { }\n");
        var dotnet = WriteFakeDotnet(roots, "exit 0");
        await using var host = await BacktestHostFixture.StartAsync(roots, EditorOverrides(roots, dotnet));

        var response = await host.Client.GetAsync("/api/workspace/source-state?path=Alpha.cs");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        Assert.AreEqual("Alpha.cs", root.GetProperty("path").GetString());
        var files = root.GetProperty("files").EnumerateArray()
            .ToDictionary(item => item.GetProperty("path").GetString()!,
                item => item.GetProperty("sourceHash").GetString()!);
        // The scoped set is the selected file plus shared/**, nothing else.
        Assert.That(files.Keys, Is.EqualTo(new[] { "Alpha.cs", "shared/Helper.cs" }));
        Assert.AreEqual(await SourceHashOf(host, "Alpha.cs"), files["Alpha.cs"]);
        Assert.AreEqual(await SourceHashOf(host, "shared/Helper.cs"), files["shared/Helper.cs"]);
        var firstAggregate = root.GetProperty("aggregateHash").GetString()!;
        Assert.AreEqual(64, firstAggregate.Length);

        // An unrelated file is not in the scoped set and changes nothing.
        File.WriteAllText(Path.Combine(roots.Strategy, "Other.cs"), "public class Other { }\n// changed\n");
        using var afterOther = JsonDocument.Parse(await (await host.Client.GetAsync(
            "/api/workspace/source-state?path=Alpha.cs")).Content.ReadAsStringAsync());
        Assert.AreEqual(firstAggregate, afterOther.RootElement.GetProperty("aggregateHash").GetString());

        // A shared file is in the set: the aggregate changes.
        File.WriteAllText(Path.Combine(roots.Strategy, "shared", "Helper.cs"), "public class Helper { }\n// changed\n");
        using var afterShared = JsonDocument.Parse(await (await host.Client.GetAsync(
            "/api/workspace/source-state?path=Alpha.cs")).Content.ReadAsStringAsync());
        Assert.AreNotEqual(firstAggregate, afterShared.RootElement.GetProperty("aggregateHash").GetString(),
            "a shared file is part of the compiled set");

        // Bad paths and a missing file.
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Client.GetAsync(
            "/api/workspace/source-state?path=../escape.cs")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Client.GetAsync(
            "/api/workspace/source-state")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Client.GetAsync(
            "/api/workspace/source-state?path=nope.cs")).StatusCode);
    }
}
