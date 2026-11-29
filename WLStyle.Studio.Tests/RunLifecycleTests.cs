using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Tests;

[TestFixture]
public class RunLifecycleTests
{
    [Test]
    public void PerRunConfigIsIsolatedAndTheBaseLauncherConfigIsUnchanged()
    {
        var roots = BacktestTestSupport.NewScratch("config");
        var resolver = new RootedPathResolver(roots.Paths);
        var options = new BacktestRunOptions
        {
            LauncherConfig = "fixtures/base-config.json",
            AlgorithmAssembly = "fixtures/QuantConnect.Algorithm.CSharp.dll"
        };
        var basePath = resolver.Resolve(StudioRootPaths.NameOfLeanCheckout, options.LauncherConfig);
        var before = SHA256.HashData(File.ReadAllBytes(basePath));
        var writer = new RunConfigWriter(roots.Paths, resolver, options);
        var store = new RunStore(roots.Paths, resolver);
        var now = DateTimeOffset.UtcNow;
        foreach (var runId in new[] { "run-first", "run-second" })
        {
            store.Create(new RunManifest
            {
                Id = runId, Status = RunStatus.Queued, Phase = RunStatus.Queued,
                Strategy = BacktestTestSupport.Strategy, CreatedUtc = now, UpdatedUtc = now
            });
        }
        var firstDirectory = store.RunDirectory("run-first");
        var secondDirectory = store.RunDirectory("run-second");
        var noParameters = new Dictionary<string, string>(StringComparer.Ordinal);
        var first = writer.Write(store, "run-first", BacktestTestSupport.Strategy,
            store.Leaf("run-first", "build/QuantConnect.Algorithm.CSharp.dll"), noParameters);
        var second = writer.Write(store, "run-second", BacktestTestSupport.Strategy,
            store.Leaf("run-second", "build/QuantConnect.Algorithm.CSharp.dll"), noParameters);

        Assert.AreNotEqual(first, second);
        Assert.AreEqual(before, SHA256.HashData(File.ReadAllBytes(basePath)), "Launcher/config.json was modified");
        foreach (var (configPath, runDirectory) in new[] { (first, firstDirectory), (second, secondDirectory) })
        {
            using var document = JsonDocument.Parse(File.ReadAllText(configPath));
            var root = document.RootElement;
            Assert.AreEqual("backtesting", root.GetProperty("environment").GetString());
            Assert.AreEqual(Path.Combine(runDirectory, "storage"), root.GetProperty("object-store-root").GetString());
            Assert.AreEqual(runDirectory, root.GetProperty("results-destination-folder").GetString());
            Assert.AreEqual(BacktestTestSupport.Strategy, root.GetProperty("algorithm-type-name").GetString());
            CollectionAssert.AreEquivalent(RunConfigWriter.AllowedKeys,
                root.EnumerateObject().Select(property => property.Name).ToArray(), "config keys are not exactly the allowlist");
            Assert.AreEqual(RunConfigWriter.LogHandler, root.GetProperty("log-handler").GetString());
            Assert.AreEqual(Path.Combine(runDirectory, "build", "QuantConnect.Algorithm.CSharp.dll"),
                root.GetProperty("algorithm-location").GetString());
            Assert.IsFalse(root.TryGetProperty("environments", out _), "environment overrides leaked into the run config");
            Assert.IsFalse(root.TryGetProperty("api-access-token", out _), "base credentials leaked into the run config");
            Assert.IsTrue(Directory.Exists(Path.Combine(runDirectory, "storage")));
            Assert.IsTrue(root.GetProperty("parameters").EnumerateObject().All(property =>
                !property.Name.Contains("intrinio", StringComparison.OrdinalIgnoreCase)),
                "sample credentials from the base config leaked into the per-run config");
        }
    }

    [Test]
    public async Task CompletedRunHasImmutableManifestAndReadableArtifacts()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("complete"));
        var response = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
        Assert.AreEqual(System.Net.HttpStatusCode.Accepted, response.StatusCode,
            await response.Content.ReadAsStringAsync());
        var id = Id(await response.Content.ReadAsStringAsync());

        var manifest = await BacktestTestSupport.WaitForTerminal(host, id);
        Assert.AreEqual(RunStatus.Completed, manifest.Status);
        Assert.AreEqual(id, manifest.ResultId);
        using (var view = JsonDocument.Parse(await host.Client.GetStringAsync($"/api/runs/{id}")))
        {
            Assert.AreEqual("/?result=" + id, view.RootElement.GetProperty("resultUrl").GetString());
        }

        var runDirectory = Path.Combine(host.Roots.Results, id);
        Assert.IsTrue(File.Exists(Path.Combine(runDirectory, "result.json")));
        Assert.IsTrue(File.Exists(Path.Combine(runDirectory, "storage", "wl-scorecard", "equity-drawdown.json")));
        Assert.IsTrue(File.Exists(Path.Combine(runDirectory, "config", "lean.json")));
        Assert.IsTrue(File.Exists(Path.Combine(runDirectory, "stdout.log")));

        var store = new RunStore(host.Roots.Paths, new RootedPathResolver(host.Roots.Paths));
        Assert.IsFalse(store.TryUpdate(id, updated => updated.Status = RunStatus.Failed),
            "terminal manifest must be immutable");
        Assert.AreEqual(RunStatus.Completed, store.Load(id).Status);
        Assert.IsTrue(manifest.Events.Any(item => item.Phase == RunStatus.Running));
        Assert.IsTrue(manifest.Events.Any(item => item.Phase == RunStatus.Finalizing));
    }

    [Test]
    public async Task CancelKillsTheProcessTreeAndIsNeverMarkedCompleted()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("cancel"),
            new Dictionary<string, string>
            {
                ["Studio:Backtests:LauncherAssembly"] = "fixtures/hang-launcher.py"
            });
        var response = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
        Assert.AreEqual(System.Net.HttpStatusCode.Accepted, response.StatusCode);
        var id = Id(await response.Content.ReadAsStringAsync());
        await BacktestTestSupport.WaitForFile(Path.Combine(host.Roots.Results, id, "hang.pid"));

        var cancel = await host.PostAsync($"/api/runs/{id}/cancel", new { });
        Assert.AreEqual(System.Net.HttpStatusCode.Accepted, cancel.StatusCode);
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id);
        Assert.AreEqual(RunStatus.Cancelled, manifest.Status);
        Assert.AreNotEqual(RunStatus.Completed, manifest.Status);
        Assert.IsEmpty(manifest.ResultId);

        var runDirectory = Path.Combine(host.Roots.Results, id);
        Assert.IsFalse(File.Exists(Path.Combine(runDirectory, "result.json")), "cancelled run has a result");
        Assert.IsTrue(File.Exists(Path.Combine(runDirectory, "hang.pid")));
        AssertGrandchildGone(runDirectory);

        var again = await host.PostAsync($"/api/runs/{id}/cancel", new { });
        Assert.AreEqual(System.Net.HttpStatusCode.Conflict, again.StatusCode);
        Assert.AreEqual(RunStatus.Cancelled, (await host.Client.GetFromJsonAsync<RunManifest>($"/api/runs/{id}"))!.Status);
    }

    [Test]
    public async Task TimeoutFailsTheRunAndReapsTheProcessTree()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("timeout"),
            new Dictionary<string, string>
            {
                ["Studio:Backtests:LauncherAssembly"] = "fixtures/hang-launcher.py",
                ["Studio:Backtests:TimeoutSeconds"] = "2"
            });
        var response = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
        Assert.AreEqual(System.Net.HttpStatusCode.Accepted, response.StatusCode);
        var id = Id(await response.Content.ReadAsStringAsync());
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id);
        Assert.AreEqual(RunStatus.Failed, manifest.Status);
        StringAssert.Contains("timeout", manifest.FailureCode);
        Assert.AreNotEqual(RunStatus.Completed, manifest.Status);
        AssertGrandchildGone(Path.Combine(host.Roots.Results, id));
    }

    [Test]
    public async Task RestartReconcilesNonterminalManifestsAsInterrupted()
    {
        var roots = BacktestTestSupport.NewScratch("restart");
        var resolver = new RootedPathResolver(roots.Paths);
        var store = new RunStore(roots.Paths, resolver);
        var now = DateTimeOffset.UtcNow;
        store.Create(new RunManifest
        {
            Id = "stale-running", Status = RunStatus.Running, Phase = RunStatus.Running,
            Strategy = BacktestTestSupport.Strategy, CreatedUtc = now, UpdatedUtc = now
        });
        store.Create(new RunManifest
        {
            Id = "old-completed", Status = RunStatus.Completed, Phase = RunStatus.Completed,
            Strategy = BacktestTestSupport.Strategy, CreatedUtc = now, UpdatedUtc = now
        });

        await using var host = await BacktestHostFixture.StartAsync(roots);
        var runs = await host.Client.GetFromJsonAsync<List<RunManifest>>("/api/runs");
        Assert.NotNull(runs);
        Assert.AreEqual(RunStatus.Interrupted, runs!.Single(run => run.Id == "stale-running").Status);
        Assert.AreEqual(RunStatus.Completed, runs.Single(run => run.Id == "old-completed").Status);
        Assert.IsTrue(runs.Single(run => run.Id == "stale-running").Events.Any(item =>
            item.Phase == RunStatus.Interrupted));
    }

    [Test]
    public async Task OnlyOneJobCanBeActiveAtATime()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("single"),
            new Dictionary<string, string>
            {
                ["Studio:Backtests:LauncherAssembly"] = "fixtures/hang-launcher.py"
            });
        var first = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
        Assert.AreEqual(System.Net.HttpStatusCode.Accepted, first.StatusCode);
        var firstId = Id(await first.Content.ReadAsStringAsync());
        await WaitForPhase(host, firstId, RunStatus.Running);

        var second = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
        Assert.AreEqual(System.Net.HttpStatusCode.Conflict, second.StatusCode);

        await host.PostAsync($"/api/runs/{firstId}/cancel", new { });
        await BacktestTestSupport.WaitForTerminal(host, firstId);
        var third = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
        Assert.AreEqual(System.Net.HttpStatusCode.Accepted, third.StatusCode);
        var thirdId = Id(await third.Content.ReadAsStringAsync());
        await host.PostAsync($"/api/runs/{thirdId}/cancel", new { });
        await BacktestTestSupport.WaitForTerminal(host, thirdId);
    }

    private static string Id(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("id").GetString() ?? string.Empty;
    }

    private static async Task WaitForPhase(BacktestHostFixture host, string id, string phase)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            var manifest = await host.Client.GetFromJsonAsync<RunManifest>($"/api/runs/{id}");
            if (manifest?.Status == phase)
            {
                return;
            }
            if (manifest != null && RunStatus.IsTerminal(manifest.Status))
            {
                throw new InvalidOperationException($"Run reached {manifest.Status} before phase {phase}.");
            }
            await Task.Delay(100);
        }
        throw new TimeoutException($"Run {id} never reached phase {phase}.");
    }

    private static void AssertGrandchildGone(string runDirectory)
    {
        var path = Path.Combine(runDirectory, "hang.pid");
        if (!File.Exists(path) || !OperatingSystem.IsLinux())
        {
            return;
        }
        var pid = File.ReadAllText(path).Trim();
        var statPath = "/proc/" + pid + "/stat";
        if (!File.Exists(statPath))
        {
            return;
        }
        var state = File.ReadAllText(statPath).Split(')').Last().TrimStart().Split(' ')[0];
        Assert.AreNotEqual("Z", state, $"grandchild {pid} was not reaped");
    }
}
