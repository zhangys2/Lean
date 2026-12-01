using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// P5-B fix round 2. Like the round-1 pins, these use only HTTP, JSON, files, processes and
/// reflection-reached seams, so the same file compiles against 5f87004ab and fails there.
/// Ordering is forced with seams and barriers; deadlines below only bound observation.
/// </summary>
[TestFixture]
public class Fix2SafetyTests
{
    private const string ScoreCard = BacktestTestSupport.Strategy;
    private const string Parity = BacktestTestSupport.ParityStrategy;

    // ---- N1: one-job admission ------------------------------------------------------------

    [Test]
    public async Task N1_ConcurrentStartsAdmitExactlyOneRun()
    {
        const int requests = 8;
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("n1-admit"),
            new Dictionary<string, string> { ["Studio:Backtests:LauncherAssembly"] = "fixtures/hang-launcher.py" });
        await host.CsrfAsync();
        var arrivals = 0;
        var everyone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SetGate(host, async name =>
        {
            if (name != "admit") return;
            if (Interlocked.Increment(ref arrivals) == requests) everyone.TrySetResult();
            // Barrier: no request proceeds to admission until all of them have passed validation.
            await everyone.Task.WaitAsync(TimeSpan.FromSeconds(30));
        });

        var responses = await Task.WhenAll(Enumerable.Range(0, requests)
            .Select(_ => host.PostAsync("/api/backtests", BacktestTestSupport.Settings())));
        SetGate(host, null);
        var accepted = responses.Where(response => response.StatusCode == HttpStatusCode.Accepted).ToArray();
        try
        {
            Assert.AreEqual(1, accepted.Length, "exactly one concurrent start may be admitted");
            Assert.AreEqual(requests - 1, responses.Count(response => response.StatusCode == HttpStatusCode.Conflict));
            Assert.AreEqual(requests, arrivals, "the admission barrier was not reached by every request");
            Assert.AreEqual(1, Directory.GetDirectories(host.Roots.Results).Length,
                "a rejected start must not create a run folder");
        }
        finally
        {
            foreach (var response in accepted)
            {
                var id = Id(await response.Content.ReadAsStringAsync());
                await host.PostAsync($"/api/runs/{id}/cancel", new { });
                await BacktestTestSupport.WaitForTerminal(host, id, 30);
            }
        }
    }

    // ---- N2: lease before any disk touch --------------------------------------------------

    [Test]
    public async Task N2_RejectedSecondHostLeavesTheActiveManifestByteForByteUnchanged()
    {
        var roots = BacktestTestSupport.NewScratch("n2-lease");
        await using var first = await BacktestHostFixture.StartAsync(roots,
            new Dictionary<string, string> { ["Studio:Backtests:LauncherAssembly"] = "fixtures/hang-launcher.py" });
        var id = await StartAsync(first, BacktestTestSupport.Settings());
        await BacktestTestSupport.WaitForFile(Path.Combine(roots.Results, id, "hang.pid"));
        await WaitUntil(async () =>
        {
            using var view = JsonDocument.Parse(await Json(first, id));
            return view.RootElement.GetProperty("status").GetString() == RunStatus.Running
                   && view.RootElement.GetProperty("startedUtc").ValueKind == JsonValueKind.String;
        });
        var manifestPath = Path.Combine(roots.Results, id, "manifest.json");
        var before = await File.ReadAllBytesAsync(manifestPath);
        var treeBefore = Tree(roots.Results);

        Assert.CatchAsync<Exception>(async () => await BacktestHostFixture.StartAsync(roots),
            "a second host on the same results root must fail at startup");

        CollectionAssert.AreEqual(before, await File.ReadAllBytesAsync(manifestPath),
            "the rejected host modified the active run's manifest");
        CollectionAssert.AreEqual(treeBefore, Tree(roots.Results), "the rejected host changed the results tree");
        using (var view = JsonDocument.Parse(await Json(first, id)))
        {
            Assert.AreEqual(RunStatus.Running, view.RootElement.GetProperty("status").GetString());
        }
        await first.PostAsync($"/api/runs/{id}/cancel", new { });
        Assert.AreEqual(RunStatus.Cancelled, (await BacktestTestSupport.WaitForTerminal(first, id, 30)).Status);
    }

    // ---- N3: no URL- or smoke-triggered mutations in shipped assets ----------------------

    [Test]
    public void N3_ShippedBacktestAssetsHaveNoNavigationOrSmokeTriggers()
    {
        var folder = Path.Combine(BacktestTestSupport.RepoRoot, "WLStyle.Studio", "wwwroot", "backtest");
        foreach (var file in Directory.GetFiles(folder))
        {
            var text = File.ReadAllText(file);
            foreach (var trigger in new[]
                     {
                         "smoke", "URLSearchParams", "location.search", "location.hash", "dispatchEvent",
                         ".click()", "requestSubmit", ".submit()"
                     })
            {
                Assert.IsFalse(text.Contains(trigger, StringComparison.Ordinal),
                    $"{Path.GetFileName(file)} ships a programmatic trigger: {trigger}");
            }
        }
    }

    // ---- N4: null symbol is a field error -------------------------------------------------

    [Test]
    public async Task N4_NullSymbolIsAFieldErrorNotAServerError()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("n4-null"));
        var settings = BacktestTestSupport.Settings();
        settings.Symbols = new string[] { null };
        var response = await host.PostAsync("/api/backtests", settings);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, await response.Content.ReadAsStringAsync());
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(body.RootElement.GetProperty("errors").EnumerateArray()
            .Any(error => error.GetProperty("field").GetString() == "symbols"));
    }

    // ---- N5: run-local environment always wins; sweep matches exact entries ---------------

    [Test]
    public async Task N5_RunLocalTmpdirAndMarkerOverrideTheInheritedEnvironment()
    {
        var roots = BacktestTestSupport.NewScratch("n5-env");
        var inheritedTemp = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(roots.Results)!, "inherited-tmp")).FullName;
        var savedTemp = Environment.GetEnvironmentVariable("TMPDIR");
        var savedMarker = Environment.GetEnvironmentVariable("STUDIO_RUN_ID");
        try
        {
            Environment.SetEnvironmentVariable("TMPDIR", inheritedTemp);
            Environment.SetEnvironmentVariable("STUDIO_RUN_ID", "inherited-marker");
            await using var host = await BacktestHostFixture.StartAsync(roots,
                new Dictionary<string, string> { ["Studio:Backtests:LauncherAssembly"] = "fixtures/env-launcher.py" });
            var id = await StartAsync(host, BacktestTestSupport.Settings());
            Assert.AreEqual(RunStatus.Completed, (await BacktestTestSupport.WaitForTerminal(host, id, 30)).Status);
            using var seen = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(roots.Results, id, "env.json")));
            Assert.AreEqual(id, seen.RootElement.GetProperty("STUDIO_RUN_ID").GetString(), "inherited marker won");
            Assert.AreEqual(Path.Combine(roots.Results, id, ".tmp"), seen.RootElement.GetProperty("TMPDIR").GetString(),
                "inherited TMPDIR won over the run-local temp folder");
        }
        finally
        {
            Environment.SetEnvironmentVariable("TMPDIR", savedTemp);
            Environment.SetEnvironmentVariable("STUDIO_RUN_ID", savedMarker);
        }
    }

    [Test]
    public async Task N5_SweepIgnoresAProcessWhoseEnvironmentOnlyContainsTheMarkerAsASubstring()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("n5-decoy"),
            new Dictionary<string, string>
            {
                ["Studio:Backtests:LauncherAssembly"] = "fixtures/hang-launcher.py",
                ["Studio:Backtests:TeardownMilliseconds"] = "300"
            });
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        await BacktestTestSupport.WaitForFile(Path.Combine(host.Roots.Results, id, "hang.pid"));
        var decoyInfo = new ProcessStartInfo("sleep", "120") { UseShellExecute = false };
        decoyInfo.Environment.Remove("STUDIO_RUN_ID");
        decoyInfo.Environment["DECOY_NOTE"] = "STUDIO_RUN_ID=" + id;
        using var decoy = Process.Start(decoyInfo)!;
        try
        {
            await host.PostAsync($"/api/runs/{id}/cancel", new { });
            Assert.AreEqual(RunStatus.Cancelled, (await BacktestTestSupport.WaitForTerminal(host, id, 30)).Status);
            Assert.IsFalse(decoy.HasExited, "an unrelated process was signalled by a substring marker match");
        }
        finally
        {
            if (!decoy.HasExited) decoy.Kill();
            await decoy.WaitForExitAsync();
        }
    }

    // ---- H2: one gate for cancel, launch and the durable terminal write ------------------

    [Test]
    public async Task H2_CancelAtTheFinalLaunchCheckCreatesNoProcess()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("h2-launch"),
            new Dictionary<string, string> { ["Studio:Backtests:LauncherAssembly"] = "fixtures/gate-launcher.py" });
        var (entered, release) = InstallGate(host, "launch");
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
        // Config is already written; only process creation remains.
        Assert.IsTrue(File.Exists(Path.Combine(host.Roots.Results, id, "config", "lean.json")));
        var cancel = await host.PostAsync($"/api/runs/{id}/cancel", new { });
        Assert.AreEqual(HttpStatusCode.Accepted, cancel.StatusCode);
        release.TrySetResult();
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 30);
        Assert.AreEqual(RunStatus.Cancelled, manifest.Status);
        var runDirectory = Path.Combine(host.Roots.Results, id);
        Assert.IsFalse(File.Exists(Path.Combine(runDirectory, "ready")), "a child ran after the cancel was accepted");
        Assert.IsFalse(File.Exists(Path.Combine(runDirectory, "stdout.log")), "a process was created after cancel");
        Assert.IsFalse(manifest.Events.Any(item => item.Code is "process-started" or "launcher-started"));
        Assert.IsEmpty(MarkedProcesses(id));
    }

    [Test]
    public async Task H2_CancelRacingTheDurableCommitSeesTheCommittedStateOnDisk()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("h2-durable"));
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var fired = 0;
        SetLockedGate(host, name =>
        {
            if (name == "commit" && Interlocked.Exchange(ref fired, 1) == 0)
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            }
        });
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        Assert.IsTrue(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(30))), "commit seam not reached");
        // The terminal decision is taken and the gate is held: a cancel now must observe its outcome.
        var cancel = host.PostAsync($"/api/runs/{id}/cancel", new { });
        release.Set();
        var response = await cancel;
        var onDisk = ReadManifest(host.Roots.Results, id);
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(RunStatus.Completed, body.RootElement.GetProperty("status").GetString());
        Assert.AreEqual(RunStatus.Completed, onDisk.RootElement.GetProperty("status").GetString(),
            "the 409 status was not yet durable when it was reported");
    }

    [Test]
    public async Task H2_CancelHeldInsideItsWriteCannotBeOverwrittenAndNeverBecomesCompleted()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("h2-stale"));
        var (precommit, releaseCommit) = InstallGate(host, "precommit");
        var inCancel = new ManualResetEventSlim();
        var releaseCancel = new ManualResetEventSlim();
        SetLockedGate(host, name =>
        {
            if (name == "cancel")
            {
                inCancel.Set();
                releaseCancel.Wait(TimeSpan.FromSeconds(30));
            }
        });
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        await precommit.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var cancel = host.PostAsync($"/api/runs/{id}/cancel", new { });
        Assert.IsTrue(await Task.Run(() => inCancel.Wait(TimeSpan.FromSeconds(30))), "cancel seam not reached");
        // The worker now races to commit while the cancel is inside its own manifest write.
        releaseCommit.TrySetResult();
        releaseCancel.Set();
        Assert.AreEqual(HttpStatusCode.Accepted, (await cancel).StatusCode);
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 30);
        Assert.AreEqual(RunStatus.Cancelled, manifest.Status);
        using var onDisk = ReadManifest(host.Roots.Results, id);
        Assert.AreEqual(RunStatus.Cancelled, onDisk.RootElement.GetProperty("status").GetString());
        var codes = onDisk.RootElement.GetProperty("events").EnumerateArray()
            .Select(item => item.GetProperty("code").GetString()).ToArray();
        CollectionAssert.Contains(codes, "cancel-requested");
        CollectionAssert.Contains(codes, "run-cancelled");
        CollectionAssert.DoesNotContain(codes, "run-completed");
    }

    // ---- H3: guaranteed reaping -----------------------------------------------------------

    [Test]
    public async Task H3_TermIgnoringPipeHoldersAreDeadBeforeTheTerminalStateIsVisible()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("h3-stubborn"),
            new Dictionary<string, string>
            {
                ["Studio:Backtests:LauncherAssembly"] = "fixtures/stubborn-launcher.py",
                ["Studio:Backtests:TeardownMilliseconds"] = "500",
                ["Studio:Backtests:TimeoutSeconds"] = "120"
            });
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        var runDirectory = Path.Combine(host.Roots.Results, id);
        await BacktestTestSupport.WaitForFile(Path.Combine(runDirectory, "ready"), 30);
        var tree = new[] { "launcher.pid", "grandchild.pid", "escaped.pid" }
            .Select(name => Identity(int.Parse(File.ReadAllText(Path.Combine(runDirectory, name)).Trim())))
            .ToArray();
        Assert.IsTrue(tree.All(IsAlive), "fixture tree did not start");
        try
        {
            // The root exits on its own; both TERM-ignoring grandchildren keep the pipes open.
            File.WriteAllText(Path.Combine(runDirectory, "parent-first"), "1");
            var clock = Stopwatch.StartNew();
            File.WriteAllText(Path.Combine(runDirectory, "release"), "1");
            string status = null;
            while (clock.Elapsed < TimeSpan.FromSeconds(40))
            {
                using var view = JsonDocument.Parse(await Json(host, id));
                status = view.RootElement.GetProperty("status").GetString();
                if (RunStatus.IsTerminal(status))
                {
                    // Checked at the first observation of a terminal state.
                    foreach (var member in tree)
                    {
                        Assert.IsFalse(IsAlive(member), $"process {member.Pid} is alive after the run became {status}");
                    }
                    break;
                }
                await Task.Delay(50);
            }
            Assert.AreEqual(RunStatus.Completed, status);
            Assert.Less(clock.Elapsed, TimeSpan.FromSeconds(20), "the run did not end within the reap bound");
        }
        finally
        {
            foreach (var member in tree.Where(IsAlive))
            {
                try { Process.GetProcessById(member.Pid).Kill(); } catch (Exception) { }
            }
        }
    }

    // ---- H5: no free text to the browser, including legacy manifests ----------------------

    private static readonly string[] LegacyMarkers =
    {
        "marker-host.example.internal", "/home/marker-user", "IOException", "InvalidOperationException",
        "marker-revision"
    };

    [Test]
    public async Task H5_LegacyManifestFreeTextIsMappedToCodesInJsonSseAndCancel()
    {
        var roots = BacktestTestSupport.NewScratch("h5-legacy");
        var run = Directory.CreateDirectory(Path.Combine(roots.Results, "legacy-run")).FullName;
        File.WriteAllText(Path.Combine(run, ".run-owned"), string.Empty);
        File.WriteAllText(Path.Combine(run, "manifest.json"), LegacyManifest);
        await using var host = await BacktestHostFixture.StartAsync(roots);

        var bodies = new List<string>
        {
            await host.Client.GetStringAsync("/api/runs"),
            await Json(host, "legacy-run"),
            await Sse(host, "legacy-run"),
            await Sse(host, "legacy-run", 1),
            await Sse(host, "legacy-run", 2)
        };
        var cancel = await host.PostAsync("/api/runs/legacy-run/cancel", new { });
        bodies.Add(await cancel.Content.ReadAsStringAsync());
        foreach (var body in bodies)
        {
            foreach (var marker in LegacyMarkers)
            {
                Assert.IsFalse(body.Contains(marker, StringComparison.Ordinal), $"'{marker}' reached the browser: {body}");
            }
        }
        using var view = JsonDocument.Parse(bodies[1]);
        Assert.AreEqual("unknown-error", view.RootElement.GetProperty("failureReason").GetString());
        Assert.AreEqual("unknown-error", view.RootElement.GetProperty("failureCode").GetString());
        StringAssert.Contains("run-unknown-error", bodies[4], "terminal reconnect frame must carry a safe code");
    }

    [Test]
    public async Task H5_CorruptManifestUnderDevelopmentReturnsAFixedCodeNotAnExceptionPage()
    {
        var roots = BacktestTestSupport.NewScratch("h5-dev");
        var run = Directory.CreateDirectory(Path.Combine(roots.Results, "broken-run")).FullName;
        File.WriteAllText(Path.Combine(run, ".run-owned"), string.Empty);
        File.WriteAllText(Path.Combine(run, "manifest.json"),
            "{\"id\":\"broken-run\",\"status\":\"failed\",\"failureReason\":\"marker-host.example.internal /home/marker-user");
        await using var host = await BacktestHostFixture.StartAsync(roots, args: new[] { "--environment=Development" });
        var detailResponse = await host.Client.GetAsync("/api/runs/broken-run");
        var detailBody = await detailResponse.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, detailResponse.StatusCode, detailBody);
        using (var json = JsonDocument.Parse(detailBody))
        {
            Assert.AreEqual(RunStatus.Failed, json.RootElement.GetProperty("status").GetString());
            Assert.AreEqual("projection-failed", json.RootElement.GetProperty("failureCode").GetString());
        }
        foreach (var marker in LegacyMarkers.Append("Exception").Append("/home/"))
        {
            Assert.IsFalse(detailBody.Contains(marker, StringComparison.Ordinal), $"detail leaked '{marker}'");
        }
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sseResponse = await host.Client.GetAsync(
            "/api/runs/broken-run/events", HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.AreEqual(HttpStatusCode.OK, sseResponse.StatusCode, "the SSE opener must not 500");
        var list = await host.Client.GetAsync("/api/runs");
        Assert.AreEqual(HttpStatusCode.OK, list.StatusCode);
        StringAssert.DoesNotContain("marker-host", await list.Content.ReadAsStringAsync());
    }

    // ---- H1 remainder ---------------------------------------------------------------------

    [Test]
    public async Task H1_SubRoundingCommissionIsRejectedNotSilentlyIgnored()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("h1-tiny"));
        var settings = BacktestTestSupport.Settings();
        settings.CommissionPerShare = 0.000000001m;
        var response = await host.PostAsync("/api/backtests", settings);
        var text = await response.Content.ReadAsStringAsync();
        if (response.StatusCode == HttpStatusCode.Accepted)
        {
            await BacktestTestSupport.WaitForTerminal(host, Id(text), 30);
        }
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, text);
        using var body = JsonDocument.Parse(text);
        Assert.IsTrue(body.RootElement.GetProperty("errors").EnumerateArray()
            .Any(error => error.GetProperty("field").GetString() == "commissionPerShare"));
    }

    [Test]
    public async Task H1_StrategyWithUnpublishedFixedValuesIsRunnableWithDefaults()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("h1-unmapped"));
        using var catalog = JsonDocument.Parse(await host.Client.GetStringAsync("/api/strategies"));
        var unmapped = catalog.RootElement.EnumerateArray().First(strategy =>
            strategy.GetProperty("capabilities").EnumerateArray()
                .Any(capability => capability.GetProperty("key").GetString() == "wl-cash"
                    && capability.GetProperty("fixedValue").ValueKind == JsonValueKind.Null));
        Assert.IsTrue(unmapped.TryGetProperty("runnable", out var runnable), "catalog does not say whether a strategy can run");
        Assert.IsTrue(runnable.GetBoolean(), "strategies without published fixed settings must be runnable");
        var cash = unmapped.GetProperty("capabilities").EnumerateArray()
            .First(capability => capability.GetProperty("key").GetString() == "wl-cash");
        Assert.IsTrue(cash.GetProperty("applicable").GetBoolean());
        Assert.AreEqual(StrategyCatalog.StrategyDefaultUnpublished, cash.GetProperty("reason").GetString());
        // Blank overrides: only symbols/resolution required for the request shape; engine defaults apply.
        var settings = new BacktestSettings
        {
            Strategy = unmapped.GetProperty("typeName").GetString()!,
            Dataset = "local-lean",
            Symbols = new[] { "SPY" },
            Resolution = "Minute",
            Sizer = "Quantity"
        };
        var response = await host.PostAsync("/api/backtests", settings);
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync());
        using var started = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var id = started.RootElement.GetProperty("id").GetString()!;
        Assert.AreEqual(RunStatus.Completed, (await BacktestTestSupport.WaitForTerminal(host, id, 60)).Status);
    }

    [Test]
    public async Task H1_TradedSymbolsKeepTheirProvenanceAndAreNotTheEffectiveUniverse()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("h1-traded"),
            new Dictionary<string, string> { ["Studio:Backtests:LauncherAssembly"] = "fixtures/traded-launcher.py" });
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        Assert.AreEqual(RunStatus.Completed, (await BacktestTestSupport.WaitForTerminal(host, id, 30)).Status);
        using var view = JsonDocument.Parse(await Json(host, id));
        var effective = view.RootElement.GetProperty("effective");
        Assert.AreEqual("unknown", effective.GetProperty("symbols").GetString(),
            "symbols derived from events/trades are not the effective universe");
        Assert.IsTrue(effective.TryGetProperty("tradedSymbols", out var traded), "traded symbols missing");
        Assert.AreEqual("SPY", traded.GetString());
        StringAssert.Contains("not the configured universe", effective.GetProperty("tradedSymbolsSource").GetString());
    }

    // ---- M1: shutdown joins workers ------------------------------------------------------

    [Test]
    public async Task M1_ShutdownWaitsForAWorkerParkedBeforeLaunchAndNoChildIsCreated()
    {
        var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("m1-join"),
            new Dictionary<string, string> { ["Studio:Backtests:LauncherAssembly"] = "fixtures/gate-launcher.py" });
        var (entered, release) = InstallGate(host, "prelaunch");
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var results = host.Roots.Results;
        var stop = host.DisposeAsync().AsTask();
        try
        {
            // Observe the shutdown request (or, on a broken runner, a premature terminal state).
            await WaitUntil(() =>
            {
                using var manifest = ReadManifest(results, id);
                var status = manifest.RootElement.GetProperty("status").GetString();
                return Task.FromResult(RunStatus.IsTerminal(status) || manifest.RootElement.GetProperty("events")
                    .EnumerateArray().Any(item => item.GetProperty("code").GetString() == "shutdown-requested"));
            });
            using (var parked = ReadManifest(results, id))
            {
                Assert.IsFalse(RunStatus.IsTerminal(parked.RootElement.GetProperty("status").GetString()),
                    "shutdown reported a terminal state while the worker had not finished");
            }
            Assert.IsFalse(stop.IsCompleted, "shutdown returned before joining the worker");
        }
        finally
        {
            release.TrySetResult();
            await stop.WaitAsync(TimeSpan.FromSeconds(60));
        }
        using var final = ReadManifest(results, id);
        Assert.AreEqual(RunStatus.Cancelled, final.RootElement.GetProperty("status").GetString());
        Assert.AreEqual("shutdown", final.RootElement.GetProperty("failureCode").GetString());
        Assert.IsFalse(File.Exists(Path.Combine(results, id, "ready")), "a child was launched during shutdown");
        Assert.IsEmpty(MarkedProcesses(id));
    }

    // ---- M2: console-only logging and an exact config key set ------------------------------

    [Test]
    public async Task M2_RunConfigIsExactlyTheAllowlistWithConsoleOnlyLogging()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("m2-keys"));
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        await BacktestTestSupport.WaitForTerminal(host, id, 30);
        using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(host.Roots.Results, id, "config", "lean.json")));
        var expected = new[]
        {
            "environment", "live-mode", "algorithm-type-name", "algorithm-language", "algorithm-location",
            "data-folder", "results-destination-folder", "object-store-root", "log-handler", "object-store",
            "job-queue-handler", "setup-handler", "result-handler", "data-feed-handler", "data-provider",
            "data-aggregator", "map-file-provider", "factor-file-provider", "debugging", "show-missing-data-logs",
            "parameters"
        };
        CollectionAssert.AreEquivalent(expected, config.RootElement.EnumerateObject().Select(item => item.Name).ToArray());
        Assert.AreEqual("QuantConnect.Logging.ConsoleLogHandler", config.RootElement.GetProperty("log-handler").GetString(),
            "a file log handler would bypass the byte-bounded capture");
    }

    // ---- M3: fresh folders and per-run leaves ----------------------------------------------

    [Test]
    public void M3_APreexistingFolderWithoutTheSentinelIsNeverReused()
    {
        var roots = BacktestTestSupport.NewScratch("m3-fresh");
        var store = new RunStore(roots.Paths, new RootedPathResolver(roots.Paths));
        var folder = Directory.CreateDirectory(Path.Combine(roots.Results, "preexisting-run")).FullName;
        File.WriteAllText(Path.Combine(folder, "stale.txt"), "foreign");
        var now = DateTimeOffset.UtcNow;
        Assert.Throws<IOException>(() => store.Create(new RunManifest
        {
            Id = "preexisting-run", Status = RunStatus.Queued, Phase = RunStatus.Queued,
            Strategy = ScoreCard, CreatedUtc = now, UpdatedUtc = now
        }));
        CollectionAssert.AreEquivalent(new[] { "stale.txt" }, Directory.GetFiles(folder).Select(Path.GetFileName).ToArray(),
            "the existing folder was adopted as a run");
    }

    [Test]
    public async Task M3_AnInRootManifestAliasIsNotServedAsAnotherRun()
    {
        var roots = BacktestTestSupport.NewScratch("m3-alias");
        var store = new RunStore(roots.Paths, new RootedPathResolver(roots.Paths));
        var now = DateTimeOffset.UtcNow;
        store.Create(new RunManifest
        {
            Id = "alias-target", Status = RunStatus.Completed, Phase = RunStatus.Completed,
            Strategy = ScoreCard, CreatedUtc = now, UpdatedUtc = now
        });
        var alias = Directory.CreateDirectory(Path.Combine(roots.Results, "alias-run")).FullName;
        File.WriteAllText(Path.Combine(alias, ".run-owned"), string.Empty);
        File.CreateSymbolicLink(Path.Combine(alias, "manifest.json"), Path.Combine(roots.Results, "alias-target", "manifest.json"));
        await using var host = await BacktestHostFixture.StartAsync(roots);
        var response = await host.Client.GetAsync("/api/runs/alias-run");
        Assert.AreNotEqual(HttpStatusCode.OK, response.StatusCode, "a linked manifest was served as run 'alias-run'");
        using var list = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs"));
        Assert.AreEqual(1, list.RootElement.GetArrayLength(), "the aliased manifest was listed twice");
    }

    // ---- M4: every symbol, real archives ---------------------------------------------------

    [Test]
    public async Task M4_EverySymbolIsCheckedNotOnlyTheFirst()
    {
        var roots = BacktestTestSupport.NewScratch("m4-every");
        File.Delete(Path.Combine(roots.Data, "equity", "usa", "daily", "iwm.zip"));
        await using var host = await BacktestHostFixture.StartAsync(roots);
        var response = await host.PostAsync("/api/backtests", ParitySettings());
        var text = await response.Content.ReadAsStringAsync();
        await StopIfAccepted(host, response, text);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, "missing IWM data was not detected");
        StringAssert.Contains("IWM", text);
    }

    [Test]
    public async Task M4_CorruptMinuteArchiveIsNotLocalData()
    {
        var roots = BacktestTestSupport.NewScratch("m4-corrupt");
        File.WriteAllBytes(Path.Combine(roots.Data, "equity", "usa", "minute", "spy", "20131007_trade.zip"),
            Encoding.ASCII.GetBytes("not a zip archive"));
        await using var host = await BacktestHostFixture.StartAsync(roots);
        var response = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
        var text = await response.Content.ReadAsStringAsync();
        await StopIfAccepted(host, response, text);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, "a corrupt archive counted as data");
    }

    [Test]
    public async Task M4_DailyArchiveWithoutRowsInTheRequestedDatesIsRejected()
    {
        var roots = BacktestTestSupport.NewScratch("m4-dates");
        var spy = Path.Combine(roots.Data, "equity", "usa", "daily", "spy.zip");
        File.Delete(spy);
        using (var zip = ZipFile.Open(spy, ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(zip.CreateEntry("spy.csv").Open());
            writer.WriteLine("19990104 00:00,1000000,1010000,990000,1000000,100");
            writer.WriteLine("19990105 00:00,1000000,1010000,990000,1000000,100");
        }
        await using var host = await BacktestHostFixture.StartAsync(roots);
        var response = await host.PostAsync("/api/backtests", ParitySettings());
        var text = await response.Content.ReadAsStringAsync();
        await StopIfAccepted(host, response, text);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, "SPY rows outside 2010-2020 counted as coverage");
        StringAssert.Contains("SPY", text);
    }

    // ---- M5: verified binding per declaration and engine parsers --------------------------

    [Test]
    public async Task M5_ExportWithoutIdentityFieldsLeavesParametersUnavailable()
    {
        var roots = BacktestTestSupport.NewScratch("m5-identity");
        WriteParitySidecar(roots, identity: false, "lookback");
        await using var host = await BacktestHostFixture.StartAsync(roots);
        var settings = ParitySettings();
        settings.Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["lookback"] = "20" };
        var response = await host.PostAsync("/api/backtests", settings);
        var text = await response.Content.ReadAsStringAsync();
        await StopIfAccepted(host, response, text);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, "an unbound export enabled an override");
    }

    [Test]
    public async Task M5_PartialExportEnablesOnlyTheExportedDeclaration()
    {
        var roots = BacktestTestSupport.NewScratch("m5-partial");
        WriteParitySidecar(roots, identity: true, "lookback");
        await using var host = await BacktestHostFixture.StartAsync(roots);
        using (var catalog = JsonDocument.Parse(await host.Client.GetStringAsync("/api/strategies/" + Parity)))
        {
            var parameters = catalog.RootElement.GetProperty("parameters").EnumerateArray()
                .ToDictionary(item => item.GetProperty("name").GetString()!, item => item);
            Assert.IsTrue(parameters["riskPct"].TryGetProperty("applicable", out var riskApplicable),
                "per-declaration applicability missing");
            Assert.IsFalse(riskApplicable.GetBoolean());
            Assert.IsTrue(parameters["lookback"].GetProperty("applicable").GetBoolean());
        }
        var settings = ParitySettings();
        settings.Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["riskPct"] = "2" };
        var response = await host.PostAsync("/api/backtests", settings);
        var text = await response.Content.ReadAsStringAsync();
        await StopIfAccepted(host, response, text);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, "an unexported declaration was accepted");
    }

    [Test]
    public async Task M5_IntegerParameterTextMustParseWithTheEngineParser()
    {
        // Fast is AddParameter int; lookback is decimal. Bind a build-matched SmaCross export.
        var roots = BacktestTestSupport.NewScratch("m5-parser");
        var sma = "QuantConnect.Algorithm.CSharp.WLStyle.SmaCrossWLStyle";
        var digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(
            Path.Combine(roots.Lean, "fixtures", "QuantConnect.Algorithm.CSharp.dll")))).ToLowerInvariant();
        File.WriteAllText(Path.Combine(roots.Strategy, sma + ".parameter-export.json"),
            "{ \"strategy\": \"" + sma + "\", \"buildHash\": \"" + digest + "\", \"parameters\": ["
            + "{ \"name\": \"Fast\", \"type\": \"int\", \"default\": 10, \"min\": 5, \"max\": 15, \"step\": 1 } ] }");
        await using var host = await BacktestHostFixture.StartAsync(roots);
        foreach (var text in new[] { "20.0", "2e1" })
        {
            var settings = BacktestTestSupport.Settings(sma);
            settings.Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["Fast"] = text };
            var response = await host.PostAsync("/api/backtests", settings);
            var body = await response.Content.ReadAsStringAsync();
            await StopIfAccepted(host, response, body);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode,
                $"'{text}' would make Lean's Convert.ChangeType(int) throw");
        }
    }

    // ---- M6: ring buffer with explicit gaps; truthful launch failure ------------------------

    [Test]
    public async Task M6_EventRingDropsTheOldestEventsAndReconnectGetsAGapFrame()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("m6-ring"),
            new Dictionary<string, string>
            {
                ["Studio:Backtests:LauncherAssembly"] = "fixtures/chatty-launcher.py",
                ["Studio:Backtests:MaxEventCount"] = "10",
                ["Studio:Backtests:OutputEventLines"] = "50"
            });
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        Assert.AreEqual(RunStatus.Completed, (await BacktestTestSupport.WaitForTerminal(host, id, 60)).Status);
        using var view = JsonDocument.Parse(await Json(host, id));
        var events = view.RootElement.GetProperty("events").EnumerateArray()
            .Select(item => item.GetProperty("sequence").GetInt64()).ToArray();
        var last = view.RootElement.GetProperty("lastEventSequence").GetInt64();
        Assert.AreEqual(10, events.Length, "persisted events are not bounded by the ring size");
        Assert.Greater(last, 10L);
        Assert.AreEqual(last - 10, view.RootElement.GetProperty("eventsDropped").GetInt64());
        CollectionAssert.AreEqual(Enumerable.Range((int)(last - 9), 10).Select(value => (long)value).ToArray(), events);

        var sse = await Sse(host, id, 1);
        Assert.AreEqual(1, Count(sse, "event: gap"), "a reconnect behind the ring must be told about the gap");
        StringAssert.Contains($"\"to\":{last - 10}", sse);
        Assert.AreEqual(1, Count(sse, "event: terminal"));
    }

    [Test]
    public async Task M6_MissingLauncherIsReportedAsLaunchFailedWithoutARunningPhase()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("m6-launch"),
            new Dictionary<string, string> { ["Studio:Backtests:LauncherAssembly"] = "fixtures/no-such-launcher.py" });
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 30);
        Assert.AreEqual(RunStatus.Failed, manifest.Status);
        using var view = JsonDocument.Parse(await Json(host, id));
        Assert.AreEqual("launch-failed", view.RootElement.GetProperty("failureCode").GetString());
        Assert.IsFalse(manifest.Events.Any(item => item.Phase == RunStatus.Running), "running was reported for a launch that failed");
    }

    // ---- M7: completed only after a completed result imports --------------------------------

    [Test]
    public async Task M7_ValidButIncompleteSummaryIsNotCompleted()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("m7-empty"),
            new Dictionary<string, string> { ["Studio:Backtests:LauncherAssembly"] = "fixtures/empty-summary-launcher.py" });
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 30);
        Assert.AreEqual(RunStatus.Failed, manifest.Status, "an exit-zero run with an empty summary was marked completed");
        using var view = JsonDocument.Parse(await Json(host, id));
        Assert.AreEqual("result-incomplete", view.RootElement.GetProperty("failureCode").GetString());
        Assert.IsEmpty(view.RootElement.GetProperty("resultId").GetString());
    }

    // ---- M8: digest of the bytes Lean actually loads ---------------------------------------

    [Test]
    public async Task M8_ManifestDigestIsOfTheImmutableCopyLeanIsPointedAt()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("m8-launch"),
            new Dictionary<string, string> { ["Studio:Backtests:LauncherAssembly"] = "fixtures/hash-launcher.py" });
        var (entered, release) = InstallGate(host, "prelaunch");
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
        // Replace the configured build between start and launch.
        var configured = Path.Combine(host.Roots.Lean, "fixtures", "QuantConnect.Algorithm.CSharp.dll");
        await File.AppendAllTextAsync(configured, "replaced");
        var replaced = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(configured))).ToLowerInvariant();
        release.TrySetResult();
        Assert.AreEqual(RunStatus.Completed, (await BacktestTestSupport.WaitForTerminal(host, id, 30)).Status);
        using var launched = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(host.Roots.Results, id, "launched.json")));
        using var view = JsonDocument.Parse(await Json(host, id));
        var digest = view.RootElement.GetProperty("buildDigest").GetString();
        Assert.AreEqual("sha256:" + launched.RootElement.GetProperty("sha256").GetString(), digest,
            "the manifest digest is not of the file the engine was pointed at");
        Assert.AreNotEqual("sha256:" + replaced, digest);
        StringAssert.StartsWith(Path.Combine(host.Roots.Results, id) + Path.DirectorySeparatorChar,
            launched.RootElement.GetProperty("location").GetString(), "Lean was pointed at a mutable shared build");
    }

    // ---- helpers ---------------------------------------------------------------------------

    private const string LegacyManifest = """
        {
          "id": "legacy-run",
          "status": "failed",
          "phase": "failed",
          "strategy": "QuantConnect.Algorithm.CSharp.WLStyle.WLParityDemo",
          "dataset": "local-lean",
          "symbols": ["SPY", "/home/marker-user"],
          "resolution": "Daily",
          "startDate": "2010-01-01",
          "endDate": "2020-12-31",
          "sizer": "Quantity /home/marker-user",
          "parameters": { "marker-host.example.internal": "/home/marker-user", "lookback": "20" },
          "requested": { "symbols": ["SPY"], "resolution": "Daily", "start": "2010-01-01", "end": "IOException",
                         "cash": "100000", "margin": "1", "sizer": "marker-host.example.internal",
                         "commission": "0", "slippage": "0", "parameters": {} },
          "effective": { "symbols": "marker-host.example.internal", "start": "/home/marker-user", "cash": "100000",
                         "source": "InvalidOperationException" },
          "buildAssembly": "/home/marker-user/build/QuantConnect.Algorithm.CSharp.dll",
          "buildDigest": "sha256:marker-host.example.internal",
          "sourceRevision": "marker-revision /home/marker-user",
          "builtType": "System.IO.IOException: marker-host.example.internal",
          "configPath": "/home/marker-user/config/lean.json",
          "stdoutPath": "/home/marker-user/stdout.log",
          "resultId": "marker-host.example.internal",
          "failureCode": "System.InvalidOperationException: /home/marker-user",
          "failureReason": "System.IO.IOException: Could not open /home/marker-user/secret on marker-host.example.internal",
          "lastEventSequence": 2,
          "createdUtc": "2026-11-01T00:00:00+00:00",
          "updatedUtc": "2026-11-01T00:00:00+00:00",
          "completedUtc": "2026-11-01T00:01:00+00:00",
          "events": [
            { "sequence": 1, "atUtc": "2026-11-01T00:00:00+00:00", "phase": "queued", "level": "info",
              "code": "run-queued", "counters": {} },
            { "sequence": 2, "atUtc": "2026-11-01T00:01:00+00:00", "phase": "failed",
              "level": "IOException", "code": "run-System.IO.IOException at /home/marker-user marker-host.example.internal",
              "message": "Unhandled InvalidOperationException on marker-host.example.internal",
              "counters": { "marker-host.example.internal": 1 } }
          ]
        }
        """;

    private static BacktestSettings ParitySettings()
    {
        var settings = BacktestTestSupport.Settings(Parity);
        settings.Symbols = new[] { "SPY", "QQQ", "IWM" };
        settings.Resolution = "Daily";
        settings.StartDate = "2010-01-01";
        settings.EndDate = "2020-12-31";
        return settings;
    }

    private static void WriteParitySidecar(BacktestRoots roots, bool identity, params string[] names)
    {
        var digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(
            Path.Combine(roots.Lean, "fixtures", "QuantConnect.Algorithm.CSharp.dll")))).ToLowerInvariant();
        var entries = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["lookback"] = "{ \"name\": \"lookback\", \"type\": \"decimal\", \"default\": 20, \"min\": 10, \"max\": 40, \"step\": 10 }",
            ["riskPct"] = "{ \"name\": \"riskPct\", \"type\": \"decimal\", \"default\": 2, \"min\": 1, \"max\": 3, \"step\": 1 }"
        };
        var header = identity ? $"\"strategy\": \"{Parity}\", \"buildHash\": \"{digest}\", " : string.Empty;
        File.WriteAllText(Path.Combine(roots.Strategy, Parity + ".parameter-export.json"),
            "{ " + header + "\"parameters\": [" + string.Join(", ", names.Select(name => entries[name])) + "] }");
    }

    private static async Task StopIfAccepted(BacktestHostFixture host, HttpResponseMessage response, string text)
    {
        if (response.StatusCode == HttpStatusCode.Accepted)
        {
            var id = Id(text);
            await host.PostAsync($"/api/runs/{id}/cancel", new { });
            await BacktestTestSupport.WaitForTerminal(host, id, 60);
        }
    }

    private static async Task<string> StartAsync(BacktestHostFixture host, object settings)
    {
        var response = await host.PostAsync("/api/backtests", settings);
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync());
        return Id(await response.Content.ReadAsStringAsync());
    }

    private static string Id(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("id").GetString() ?? string.Empty;
    }

    private static async Task<string> Json(BacktestHostFixture host, string id)
    {
        var response = await host.Client.GetAsync($"/api/runs/{id}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static JsonDocument ReadManifest(string results, string id) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(results, id, "manifest.json")));

    private static async Task<string> Sse(BacktestHostFixture host, string id, long lastEventId = 0)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/runs/{id}/events");
        if (lastEventId > 0)
        {
            request.Headers.Add("Last-Event-ID", lastEventId.ToString(CultureInfo.InvariantCulture));
        }
        var response = await host.Client.SendAsync(request, timeout.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(timeout.Token);
    }

    private static int Count(string text, string value) => text.Split(value, StringSplitOptions.None).Length - 1;

    private static async Task WaitUntil(Func<Task<bool>> condition, int seconds = 30)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if (await condition()) return;
            }
            catch (Exception exception) when (exception is IOException or JsonException)
            {
                // A file mid-replace: observe again.
            }
            await Task.Delay(20);
        }
        Assert.Fail("condition was not observed within the deadline");
    }

    private static string[] Tree(string root) => Directory.GetFiles(root, "*", SearchOption.AllDirectories)
        .Where(path => !path.EndsWith(".log", StringComparison.Ordinal))
        .Select(path => Path.GetRelativePath(root, path) + "|" + new FileInfo(path).Length + "|"
                        + File.GetLastWriteTimeUtc(path).Ticks)
        .OrderBy(entry => entry, StringComparer.Ordinal).ToArray();

    private static object Coordinator(BacktestHostFixture host)
    {
        var coordinator = host.Services.GetService(typeof(RunCoordinator));
        Assert.NotNull(coordinator, "host-owned coordinator seam missing");
        return coordinator;
    }

    private static void SetGate(BacktestHostFixture host, Func<string, Task> gate)
    {
        var coordinator = Coordinator(host);
        var property = coordinator.GetType().GetProperty("Gate");
        Assert.NotNull(property, "deterministic gate seam missing");
        property!.SetValue(coordinator, gate);
    }

    private static void SetLockedGate(BacktestHostFixture host, Action<string> gate)
    {
        var coordinator = Coordinator(host);
        var property = coordinator.GetType().GetProperty("LockedGate");
        Assert.NotNull(property, "seam inside the run gate is missing: cancel and the durable commit are not one critical section");
        property!.SetValue(coordinator, gate);
    }

    private static (TaskCompletionSource Entered, TaskCompletionSource Release) InstallGate(
        BacktestHostFixture host, string target)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SetGate(host, async name =>
        {
            if (string.Equals(name, target, StringComparison.Ordinal))
            {
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
            }
        });
        return (entered, release);
    }

    private sealed record ProcessIdentity(int Pid, string StartTime);

    private static ProcessIdentity Identity(int pid) => new(pid, Stat(pid).StartTime);

    private static (string State, string StartTime) Stat(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
            return (fields[0], fields.Length > 19 ? fields[19] : string.Empty);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (string.Empty, string.Empty);
        }
    }

    /// <summary>Alive means the same process (by start time) exists and is not a zombie.</summary>
    private static bool IsAlive(ProcessIdentity identity)
    {
        var (state, start) = Stat(identity.Pid);
        return state.Length != 0 && state is not ("Z" or "X") && start == identity.StartTime;
    }

    /// <summary>Live processes whose environment has the exact entry STUDIO_RUN_ID=&lt;id&gt;.</summary>
    private static IReadOnlyList<int> MarkedProcesses(string runId)
    {
        var entry = "STUDIO_RUN_ID=" + runId;
        var ids = new List<int>();
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), out var pid) || pid <= 1 || pid == Environment.ProcessId)
            {
                continue;
            }
            try
            {
                var environment = Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(directory, "environ")));
                if (environment.Split('\0').Contains(entry, StringComparer.Ordinal) && IsAlive(Identity(pid)))
                {
                    ids.Add(pid);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
        return ids;
    }
}
