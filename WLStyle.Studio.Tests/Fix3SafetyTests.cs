using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// P5-B fix round 3. Same rules as round 2: HTTP, files, processes and reflection-reached seams
/// only, so this file compiles against 4a4898cd8. Where old code has no hook inside a critical
/// window, the test says so; everything else fails there on behaviour.
/// </summary>
[TestFixture]
public class Fix3SafetyTests
{
    private const string Parity = BacktestTestSupport.ParityStrategy;

    // ---- D1: durable terminal commit ---------------------------------------------------------

    [Test]
    public async Task D1_SentinelLostBeforeTerminalCommitIsAPersistenceFaultThatKeepsTheSlot()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("d1-sentinel"));
        var (entered, release) = InstallGate(host, "precommit");
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        File.Delete(Path.Combine(host.Roots.Results, id, ".run-owned"));
        release.TrySetResult();

        var status = await WaitForSettled(host, id);
        Assert.AreEqual("persistence-fault", status, "a commit without a durable record was reported");
        var next = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
        var nextText = await next.Content.ReadAsStringAsync();
        await StopIfAccepted(host, next, nextText);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, next.StatusCode, "a second run was admitted: " + nextText);
        StringAssert.Contains("persistence-fault", nextText);
        var cancel = await host.PostAsync($"/api/runs/{id}/cancel", new { });
        Assert.AreNotEqual(HttpStatusCode.Conflict, cancel.StatusCode,
            "409 already-terminal was answered without a durable terminal record");
    }

    [Test]
    public async Task D1_UnwritableRunFolderAtCommitNeverAnswersAFinalStatus()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("d1-readonly"));
        var (entered, release) = InstallGate(host, "precommit");
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var run = Path.Combine(host.Roots.Results, id);
        File.SetUnixFileMode(run, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            release.TrySetResult();
            // Observation only (no mutation): give either runner time to attempt its commit.
            await TryWaitUntil(async () =>
            {
                using var view = JsonDocument.Parse(await Json(host, id));
                return view.RootElement.GetProperty("status").GetString() == "persistence-fault";
            }, 10);
            var answer = await host.PostAsync($"/api/runs/{id}/cancel", new { });
            var text = await answer.Content.ReadAsStringAsync();
            Assert.AreNotEqual(HttpStatusCode.Conflict, answer.StatusCode,
                "a final status was reported for a refused terminal write: " + text);
            StringAssert.Contains("persistence-fault", text);
            using var view = JsonDocument.Parse(await Json(host, id));
            Assert.AreEqual("persistence-fault", view.RootElement.GetProperty("status").GetString());
            Assert.IsEmpty(Directory.GetFiles(run, "*.tmp"), "an uncommitted temp file was left behind");
        }
        finally
        {
            File.SetUnixFileMode(run, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [TestCase("write")]
    [TestCase("rename")]
    [TestCase("sync")]
    public async Task D1_InjectedPersistenceFaultKeepsTheSlotAndIsNeverReportedAsTerminal(string stage)
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("d1-" + stage));
        // Every seam is installed before the run starts, so a missing seam never parks a worker.
        var armed = false;
        SetProperty(host, "PersistFault", (Func<string, bool>)(name => Volatile.Read(ref armed) && name == stage));
        var (entered, release) = InstallGate(host, "precommit");
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Volatile.Write(ref armed, true);
        release.TrySetResult();

        Assert.AreEqual("persistence-fault", await WaitForSettled(host, id));
        var run = Path.Combine(host.Roots.Results, id);
        Assert.IsEmpty(Directory.GetFiles(run, "*.tmp"), "an uncommitted temp file was left behind");
        using (var disk = ReadManifest(host.Roots.Results, id))
        {
            var onDisk = disk.RootElement.GetProperty("status").GetString();
            if (stage == "sync")
            {
                Assert.AreEqual("completed", onDisk, "the rename should be visible, only its sync failed");
            }
            else
            {
                Assert.IsFalse(RunStatus.IsTerminal(onDisk), "a refused write changed the manifest");
            }
        }
        var sse = await Sse(host, id, 0, seconds: 2);
        Assert.AreEqual(0, Count(sse, "event: terminal"), "a terminal frame was streamed without a durable record");
        var next = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, next.StatusCode);
    }

    // ---- D2: literal ESRCH, fail-closed identity, quarantine ----------------------------------

    [Test]
    public async Task D2_ZombieOnlyGroupIsNotEmptyAndEndsInQuarantinedReapTimeout()
    {
        var roots = BacktestTestSupport.NewScratch("d2-zombie");
        await using var host = await BacktestHostFixture.StartAsync(roots, new Dictionary<string, string>
        {
            ["Studio:Backtests:LauncherAssembly"] = "fixtures/zombie-launcher.py",
            ["Studio:Backtests:TeardownMilliseconds"] = "200",
            ["Studio:Backtests:ReapHardCapMilliseconds"] = "1000"
        });
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        var run = Path.Combine(roots.Results, id);
        await BacktestTestSupport.WaitForFile(Path.Combine(run, "launcher.pid"), 30);
        var group = int.Parse(File.ReadAllText(Path.Combine(run, "launcher.pid")).Trim());
        var parent = int.Parse(File.ReadAllText(Path.Combine(run, "zombie-parent.pid")).Trim());
        try
        {
            var clock = Stopwatch.StartNew();
            var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 30);
            Assert.IsTrue(GroupExists(group), "fixture precondition: the group still has its zombie");
            Assert.AreEqual(RunStatus.Failed, manifest.Status, "a group with a zombie member was treated as empty");
            using var view = JsonDocument.Parse(await Json(host, id));
            Assert.AreEqual("reap-timeout", view.RootElement.GetProperty("failureCode").GetString());
            Assert.Less(clock.Elapsed, TimeSpan.FromSeconds(20));
            var next = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
            var text = await next.Content.ReadAsStringAsync();
            await StopIfAccepted(host, next, text);
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, next.StatusCode, "admission was not quarantined");
            StringAssert.Contains("reap-timeout", text);
        }
        finally
        {
            Kill(parent);
            foreach (var file in Directory.GetFiles(roots.Results, "zombie-parent.pid", SearchOption.AllDirectories))
            {
                Kill(int.Parse(File.ReadAllText(file).Trim()));
            }
        }
    }

    [Test]
    public async Task D2_UnavailablePidfdFailsClosedKeepsOwnershipAndSurvivesRestart()
    {
        var roots = BacktestTestSupport.NewScratch("d2-pidfd");
        var overrides = new Dictionary<string, string>
        {
            ["Studio:Backtests:LauncherAssembly"] = "fixtures/stubborn-launcher.py",
            ["Studio:Backtests:TeardownMilliseconds"] = "200",
            ["Studio:Backtests:ReapHardCapMilliseconds"] = "1000"
        };
        var host = await BacktestHostFixture.StartAsync(roots, overrides);
        int escaped = 0;
        var armed = false;
        try
        {
            SetProperty(host, "ProcessFault", (Func<string, bool>)(name => Volatile.Read(ref armed) && name == "pidfd-open"));
            var id = await StartAsync(host, BacktestTestSupport.Settings());
            var run = Path.Combine(roots.Results, id);
            await BacktestTestSupport.WaitForFile(Path.Combine(run, "ready"), 30);
            escaped = int.Parse(File.ReadAllText(Path.Combine(run, "escaped.pid")).Trim());
            var launcher = int.Parse(File.ReadAllText(Path.Combine(run, "launcher.pid")).Trim());
            Volatile.Write(ref armed, true);
            await host.PostAsync($"/api/runs/{id}/cancel", new { });
            var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 30);
            Assert.AreEqual(RunStatus.Failed, manifest.Status, "a member without a stable handle was treated as reaped");
            using (var view = JsonDocument.Parse(await Json(host, id)))
            {
                Assert.AreEqual("reap-timeout", view.RootElement.GetProperty("failureCode").GetString());
                Assert.IsFalse(view.RootElement.TryGetProperty("recovery", out _), "ownership details reached the browser");
            }
            Assert.IsTrue(Alive(escaped), "fail closed: no bare numeric PID fallback may signal the member");
            using (var disk = ReadManifest(roots.Results, id))
            {
                var recovery = disk.RootElement.GetProperty("recovery");
                Assert.AreEqual(launcher, recovery.GetProperty("processGroup").GetInt32());
                Assert.AreEqual("STUDIO_RUN_ID=" + id, recovery.GetProperty("marker").GetString());
            }
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable,
                (await host.PostAsync("/api/backtests", BacktestTestSupport.Settings())).StatusCode);

            await host.DisposeAsync();
            host = await BacktestHostFixture.StartAsync(roots, overrides);
            var afterRestart = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, afterRestart.StatusCode,
                "a restart admitted a run while the unreaped member is still alive");

            Kill(escaped);
            await WaitUntil(() => Task.FromResult(!Alive(escaped)));
            await host.DisposeAsync();
            host = await BacktestHostFixture.StartAsync(roots, overrides);
            var resolved = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
            Assert.AreEqual(HttpStatusCode.Accepted, resolved.StatusCode, "quarantine did not lift once ownership resolved");
            await StopIfAccepted(host, resolved, await resolved.Content.ReadAsStringAsync());
        }
        finally
        {
            if (escaped != 0) Kill(escaped);
            await host.DisposeAsync();
        }
    }

    [Test]
    public async Task D2_ForcedHardCapRecordsReapTimeoutWithinTheBoundAndQuarantines()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("d2-cap"),
            new Dictionary<string, string>
            {
                ["Studio:Backtests:LauncherAssembly"] = "fixtures/hang-launcher.py",
                ["Studio:Backtests:TeardownMilliseconds"] = "200",
                ["Studio:Backtests:ReapHardCapMilliseconds"] = "1000"
            });
        var armed = false;
        SetProperty(host, "ProcessFault", (Func<string, bool>)(name => Volatile.Read(ref armed) && name == "not-gone"));
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        await BacktestTestSupport.WaitForFile(Path.Combine(host.Roots.Results, id, "hang.pid"));
        Volatile.Write(ref armed, true);
        var clock = Stopwatch.StartNew();
        await host.PostAsync($"/api/runs/{id}/cancel", new { });
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 30);
        Assert.Less(clock.Elapsed, TimeSpan.FromSeconds(15), "the hard cap did not bound the end");
        Assert.AreEqual(RunStatus.Failed, manifest.Status);
        using var view = JsonDocument.Parse(await Json(host, id));
        Assert.AreEqual("reap-timeout", view.RootElement.GetProperty("failureCode").GetString());
        var next = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, next.StatusCode);
        StringAssert.Contains("reap-timeout", await next.Content.ReadAsStringAsync());
        using var disk = ReadManifest(host.Roots.Results, id);
        Assert.AreEqual(JsonValueKind.Object, disk.RootElement.GetProperty("recovery").ValueKind, "ownership not recorded");
    }

    // ---- H2: observable contention at each critical boundary ---------------------------------
    // Old code has no hook inside these windows (they are synchronous code between awaits), so
    // these three fail there on the missing seam; the behavioural old-red for the commit boundary
    // is D1_UnwritableRunFolderAtCommitNeverAnswersAFinalStatus above.

    [Test]
    public async Task H2_WorkerBlocksAtTheLaunchGateWhileCancelHoldsItAndNoProcessStarts()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("h2c-launch"),
            new Dictionary<string, string> { ["Studio:Backtests:LauncherAssembly"] = "fixtures/gate-launcher.py" });
        var inCancel = new ManualResetEventSlim();
        var releaseCancel = new ManualResetEventSlim();
        var launchWaiting = new ManualResetEventSlim();
        SetProperty(host, "LockedGate", (Action<string>)(name =>
        {
            if (name == "cancel") { inCancel.Set(); releaseCancel.Wait(TimeSpan.FromSeconds(30)); }
            if (name == "launch-wait") launchWaiting.Set();
        }));
        var (launch, releaseLaunch) = InstallGate(host, "launch");
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        await launch.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var cancel = host.PostAsync($"/api/runs/{id}/cancel", new { });
        Assert.IsTrue(await Task.Run(() => inCancel.Wait(TimeSpan.FromSeconds(20))), "cancel never held the run gate");
        releaseLaunch.TrySetResult();
        Assert.IsTrue(await Task.Run(() => launchWaiting.Wait(TimeSpan.FromSeconds(20))), "worker never reached the launch gate");
        // Contention observed: the worker is at the gate, cancel holds it, no process exists.
        Assert.IsFalse(File.Exists(Path.Combine(host.Roots.Results, id, "stdout.log")));
        releaseCancel.Set();
        Assert.AreEqual(HttpStatusCode.Accepted, (await cancel).StatusCode);
        Assert.AreEqual(RunStatus.Cancelled, (await BacktestTestSupport.WaitForTerminal(host, id, 30)).Status);
        Assert.IsFalse(File.Exists(Path.Combine(host.Roots.Results, id, "ready")), "a child ran after cancel won the gate");
    }

    [Test]
    public async Task H2_CancelBlocksWhileTheDurableCommitHoldsTheGateThenSeesItsOutcome()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("h2c-commit"));
        var inCommit = new ManualResetEventSlim();
        var releaseCommit = new ManualResetEventSlim();
        var cancelWaiting = new ManualResetEventSlim();
        SetProperty(host, "LockedGate", (Action<string>)(name =>
        {
            if (name == "commit" && !inCommit.IsSet) { inCommit.Set(); releaseCommit.Wait(TimeSpan.FromSeconds(30)); }
            if (name == "cancel-wait") cancelWaiting.Set();
        }));
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        Assert.IsTrue(await Task.Run(() => inCommit.Wait(TimeSpan.FromSeconds(30))), "commit never held the run gate");
        var cancel = host.PostAsync($"/api/runs/{id}/cancel", new { });
        Assert.IsTrue(await Task.Run(() => cancelWaiting.Wait(TimeSpan.FromSeconds(20))), "cancel never reached the gate");
        Assert.IsFalse(cancel.IsCompleted, "cancel answered while the commit held the gate");
        releaseCommit.Set();
        var response = await cancel;
        using var disk = ReadManifest(host.Roots.Results, id);
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(RunStatus.Completed, body.RootElement.GetProperty("status").GetString());
        Assert.AreEqual(RunStatus.Completed, disk.RootElement.GetProperty("status").GetString());
    }

    [Test]
    public async Task H2_CommitBlocksWhileCancelHoldsItsWriteAndCompletedIsNeverWritten()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("h2c-cancel"));
        var inCancel = new ManualResetEventSlim();
        var releaseCancel = new ManualResetEventSlim();
        var commitWaiting = new ManualResetEventSlim();
        SetProperty(host, "LockedGate", (Action<string>)(name =>
        {
            if (name == "cancel") { inCancel.Set(); releaseCancel.Wait(TimeSpan.FromSeconds(30)); }
            if (name == "commit-wait") commitWaiting.Set();
        }));
        var (precommit, releasePrecommit) = InstallGate(host, "precommit");
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        await precommit.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var cancel = host.PostAsync($"/api/runs/{id}/cancel", new { });
        Assert.IsTrue(await Task.Run(() => inCancel.Wait(TimeSpan.FromSeconds(20))), "cancel never held the run gate");
        releasePrecommit.TrySetResult();
        Assert.IsTrue(await Task.Run(() => commitWaiting.Wait(TimeSpan.FromSeconds(20))), "commit never reached the gate");
        using (var during = ReadManifest(host.Roots.Results, id))
        {
            Assert.IsFalse(RunStatus.IsTerminal(during.RootElement.GetProperty("status").GetString()),
                "the commit wrote while cancel held the gate");
        }
        releaseCancel.Set();
        Assert.AreEqual(HttpStatusCode.Accepted, (await cancel).StatusCode);
        Assert.AreEqual(RunStatus.Cancelled, (await BacktestTestSupport.WaitForTerminal(host, id, 30)).Status);
        using var disk = ReadManifest(host.Roots.Results, id);
        CollectionAssert.DoesNotContain(disk.RootElement.GetProperty("events").EnumerateArray()
            .Select(item => item.GetProperty("code").GetString()).ToArray(), "run-completed");
    }

    // ---- D3: provenance of stored text --------------------------------------------------------

    private static readonly string[] SameGrammarMarkers =
    {
        "marker.example.internal", "InvalidOperationException", "home/marker", "MARKERHOST", "markerParam",
        "MARKERTRADED", "build/marker.dll", "config/marker.json"
    };

    [TestCase(0)]
    [TestCase(2)]
    public async Task D3_SameGrammarStoredTextIsNotRelayed(int schema)
    {
        var roots = BacktestTestSupport.NewScratch("d3-grammar-" + schema);
        WriteOwnedManifest(roots, "grammar-run", SameGrammarManifest("grammar-run", schema));
        await using var host = await BacktestHostFixture.StartAsync(roots);
        var bodies = new[]
        {
            await host.Client.GetStringAsync("/api/runs"), await Json(host, "grammar-run"),
            await Sse(host, "grammar-run"), await Sse(host, "grammar-run", 1)
        };
        foreach (var body in bodies)
        {
            foreach (var marker in SameGrammarMarkers)
            {
                Assert.IsFalse(body.Contains(marker, StringComparison.Ordinal), $"stored '{marker}' was relayed: {body}");
            }
        }
        using var view = JsonDocument.Parse(bodies[1]);
        Assert.AreEqual("unknown-error", view.RootElement.GetProperty("failureCode").GetString(),
            "a failure recorded only as failureReason must not read as 'none'");
    }

    [Test]
    public async Task D3_AManifestNamingAnotherRunIsNotServedOrLinked()
    {
        var roots = BacktestTestSupport.NewScratch("d3-id");
        var manifest = JsonNode.Parse(SameGrammarManifest("run-other-b", 2))!.AsObject();
        manifest["status"] = "completed";
        manifest["phase"] = "completed";
        manifest["failureCode"] = "none";
        manifest["resultId"] = "run-other-b";
        manifest["strategy"] = BacktestTestSupport.Strategy;
        WriteOwnedManifest(roots, "run-folder-a", manifest.ToJsonString());
        await using var host = await BacktestHostFixture.StartAsync(roots);
        var response = await host.Client.GetAsync("/api/runs/run-folder-a");
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode, "a manifest for another run was served: " + text);
        StringAssert.DoesNotContain("run-other-b", text);
        StringAssert.DoesNotContain("run-other-b", await host.Client.GetStringAsync("/api/runs"));
    }

    // ---- D4: the loaded assembly is the snapshot ---------------------------------------------

    [Test]
    public async Task D4_ABuildWithoutItsPdbIsRefusedBecauseTheLoadPathIsUnverifiable()
    {
        var roots = BacktestTestSupport.NewScratch("d4-nopdb");
        File.Delete(Path.Combine(roots.Lean, "fixtures", "QuantConnect.Algorithm.CSharp.pdb"));
        await using var host = await BacktestHostFixture.StartAsync(roots);
        var response = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
        var text = await response.Content.ReadAsStringAsync();
        await StopIfAccepted(host, response, text);
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode, text);
        StringAssert.Contains("build-unverifiable", text);
    }

    [Test]
    [Category("RealBacktest")]
    public async Task D4_RealLeanRunsTheSnapshotAfterTheConfiguredBuildIsDestroyed()
    {
        var roots = BacktestTestSupport.NewScratch("d4-real");
        var release = Path.Combine(roots.Lean, "Launcher", "bin", "Release");
        CopyDirectory(Path.Combine(BacktestTestSupport.RepoRoot, "Launcher", "bin", "Release"), release);
        var overrides = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Studio:Roots:Data"] = Path.Combine(BacktestTestSupport.RepoRoot, "Data"),
            ["Studio:Backtests:LauncherKind"] = "dotnet",
            ["Studio:Backtests:LauncherAssembly"] = "Launcher/bin/Release/QuantConnect.Lean.Launcher.dll",
            ["Studio:Backtests:AlgorithmAssembly"] = "Launcher/bin/Release/QuantConnect.Algorithm.CSharp.dll",
            ["Studio:Backtests:WorkingDirectory"] = "Launcher/bin/Release",
            ["Studio:Backtests:DotnetPath"] = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "dotnet"),
            ["Studio:Backtests:TimeoutSeconds"] = "180"
        };
        await using var host = await BacktestHostFixture.StartAsync(roots, overrides);
        var (entered, releaseGate) = InstallGate(host, "prelaunch");
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // After admission the configured build is destroyed: only the run's snapshot can still load.
        File.WriteAllBytes(Path.Combine(release, "QuantConnect.Algorithm.CSharp.dll"), Encoding.ASCII.GetBytes("destroyed"));
        File.Delete(Path.Combine(release, "QuantConnect.Algorithm.CSharp.pdb"));
        releaseGate.TrySetResult();
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 180);
        Assert.AreEqual(RunStatus.Completed, manifest.Status, "Lean did not run the snapshot");
        var stdout = await File.ReadAllTextAsync(Path.Combine(roots.Results, id, "stdout.log"));
        StringAssert.Contains("Loading debug information with algorithm", stdout,
            "Lean did not take the byte-load path for the snapshot");
        var result = await host.Client.GetAsync($"/api/results/{id}");
        Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
    }

    // ---- D5: sidecar lifecycle without touching the build ------------------------------------

    [Test]
    public async Task D5_SidecarPublicationReplacementAndDeletionAreSeenImmediately()
    {
        var roots = BacktestTestSupport.NewScratch("d5-sidecar");
        var sidecar = Path.Combine(roots.Strategy, Parity + ".parameter-export.json");
        File.Delete(sidecar);
        await using var host = await BacktestHostFixture.StartAsync(roots);
        Assert.IsFalse(await LookbackApplicable(host), "absent export must leave lookback unavailable");

        var digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(
            Path.Combine(roots.Lean, "fixtures", "QuantConnect.Algorithm.CSharp.dll")))).ToLowerInvariant();
        File.WriteAllText(sidecar, "{ \"strategy\": \"" + Parity + "\", \"buildHash\": \"" + digest + "\", \"parameters\": ["
                                   + "{ \"name\": \"lookback\", \"type\": \"decimal\", \"default\": 20, \"min\": 10, \"max\": 40, \"step\": 10 } ] }");
        Assert.IsTrue(await LookbackApplicable(host), "a newly published export was not seen");

        File.WriteAllText(sidecar, "{ \"strategy\": \"" + Parity + "\", \"buildHash\": \"" + digest + "\", \"parameters\": ["
                                   + "{ \"name\": \"lookback\", \"type\": \"decimal\", \"default\": 20, \"min\": 40, \"max\": 10, \"step\": 10 } ] }");
        Assert.IsFalse(await LookbackApplicable(host), "a replaced, invalid export stayed enabled");

        File.Delete(sidecar);
        Assert.IsFalse(await LookbackApplicable(host), "a deleted export stayed enabled");
    }

    // ---- D6: gaps on live rollover, shared terminal fallback ---------------------------------

    [Test]
    public async Task D6_LiveRolloverSendsAnExactGapBeforeTheOnlyTerminalFrame()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("d6-rollover"),
            new Dictionary<string, string>
            {
                ["Studio:Backtests:LauncherAssembly"] = "fixtures/chatty-launcher.py",
                ["Studio:Backtests:MaxEventCount"] = "10",
                ["Studio:Backtests:OutputEventLines"] = "50"
            });
        var launch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var launchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var poll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pollEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SetProperty(host, "Gate", (Func<string, Task>)(async name =>
        {
            if (name == "prelaunch") { launchEntered.TrySetResult(); await launch.Task; }
            if (name == "sse-poll") { pollEntered.TrySetResult(); await poll.Task; }
        }));
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        await launchEntered.Task.WaitAsync(TimeSpan.FromSeconds(20));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/runs/{id}/events");
        using var response = await host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        var first = await ReadFrames(reader, frames => frames.Any(frame => frame.Contains("run-starting")), timeout.Token);
        var lastSeen = first.Select(SequenceOf).Max();
        await TryWaitUntil(() => Task.FromResult(pollEntered.Task.IsCompleted), 20);
        launch.TrySetResult();
        await BacktestTestSupport.WaitForTerminal(host, id, 60);
        poll.TrySetResult();
        var rest = await ReadFrames(reader, _ => false, timeout.Token);

        using var view = JsonDocument.Parse(await Json(host, id));
        var lastSequence = view.RootElement.GetProperty("lastEventSequence").GetInt64();
        Assert.IsTrue(rest.Count > 0 && rest[0].StartsWith("event: gap", StringComparison.Ordinal),
            "no gap frame before the retained events: " + string.Join(" | ", rest.Take(2)));
        StringAssert.Contains($"\"from\":{lastSeen + 1}", rest[0]);
        StringAssert.Contains($"\"to\":{lastSequence - 10}", rest[0]);
        Assert.AreEqual(1, first.Concat(rest).Count(frame => frame.Contains("event: terminal")));
        StringAssert.Contains("event: terminal", rest[^1], "the terminal frame must be last");
    }

    [Test]
    public async Task D6_LivePollEmitsOneTerminalFrameWhenTheDurableManifestTurnsTerminal()
    {
        var roots = BacktestTestSupport.NewScratch("d6-fallback");
        await using var host = await BacktestHostFixture.StartAsync(roots);
        var store = new RunStore(roots.Paths, new RootedPathResolver(roots.Paths));
        var now = DateTimeOffset.UtcNow;
        store.Create(new RunManifest
        {
            Id = "live-run", Status = RunStatus.Running, Phase = RunStatus.Running, Strategy = BacktestTestSupport.Strategy,
            CreatedUtc = now, UpdatedUtc = now, LastEventSequence = 1,
            Events = new List<RunEvent> { new(1, now, RunStatus.Running, "info", "process-started", new Dictionary<string, long>()) }
        });
        var poll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pollEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SetProperty(host, "Gate", (Func<string, Task>)(async name =>
        {
            if (name == "sse-poll") { pollEntered.TrySetResult(); await poll.Task; }
        }));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/runs/live-run/events");
        using var response = await host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        var first = await ReadFrames(reader, frames => frames.Count >= 1, timeout.Token);
        await TryWaitUntil(() => Task.FromResult(pollEntered.Task.IsCompleted), 5);
        // Another writer (a reconcile) makes the manifest terminal without appending an event.
        var path = Path.Combine(roots.Results, "live-run", "manifest.json");
        var node = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        node["status"] = "interrupted";
        node["phase"] = "interrupted";
        node["failureCode"] = "shutdown";
        File.WriteAllText(path + ".swap", node.ToJsonString());
        File.Move(path + ".swap", path, overwrite: true);
        poll.TrySetResult();
        List<string> rest;
        try
        {
            rest = await ReadFrames(reader, _ => false, timeout.Token);
        }
        catch (OperationCanceledException)
        {
            Assert.Fail("the live stream never ended after the manifest became terminal");
            return;
        }
        Assert.AreEqual(1, first.Concat(rest).Count(frame => frame.Contains("event: terminal")));
        StringAssert.Contains("run-shutdown", rest.Single(frame => frame.Contains("event: terminal")));
    }

    // ---- M8 generic/constructor discovery filter ----------------------------------------------

    [Test]
    public void G1_DiscoveryKeepsOnlyActivatableNonGenericStrategies()
    {
        var folder = Path.GetDirectoryName(BacktestTestSupport.NewScratch("g1-discovery").Lean)!;
        var path = Path.Combine(folder, "WLStyleDiscoveryFixture.dll");
        var builder = new PersistedAssemblyBuilder(new AssemblyName("WLStyleDiscoveryFixture"), typeof(object).Assembly);
        var module = builder.DefineDynamicModule("WLStyleDiscoveryFixture");
        var baseType = module.DefineType(StrategyCatalog.BaseTypeName,
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Class);
        var baseCtor = baseType.DefineDefaultConstructor(MethodAttributes.Family);
        baseType.CreateType();

        var eligible = module.DefineType("Fixture.EligibleStrategy", TypeAttributes.Public | TypeAttributes.Class, baseType);
        eligible.DefineDefaultConstructor(MethodAttributes.Public);
        eligible.CreateType();

        var generic = module.DefineType("Fixture.OpenGenericStrategy", TypeAttributes.Public | TypeAttributes.Class, baseType);
        generic.DefineGenericParameters("T");
        generic.DefineDefaultConstructor(MethodAttributes.Public);
        generic.CreateType();

        var noDefault = module.DefineType("Fixture.NoDefaultCtorStrategy", TypeAttributes.Public | TypeAttributes.Class, baseType);
        var ctor = noDefault.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, new[] { typeof(int) });
        var il = ctor.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, baseCtor);
        il.Emit(OpCodes.Ret);
        noDefault.CreateType();

        var hidden = module.DefineType("Fixture.PrivateCtorStrategy", TypeAttributes.Public | TypeAttributes.Class, baseType);
        hidden.DefineDefaultConstructor(MethodAttributes.Private);
        hidden.CreateType();
        builder.Save(path);

        CollectionAssert.AreEqual(new[] { "Fixture.EligibleStrategy" }, StrategyCatalog.ReadStrategyTypeNames(path).ToArray(),
            "only a public, non-generic type with a public parameterless constructor is activatable by Lean");
    }

    // ---- helpers -----------------------------------------------------------------------------

    private static string SameGrammarManifest(string id, int schema) => $$"""
        {
          "schemaVersion": {{schema}},
          "id": "{{id}}",
          "status": "failed",
          "phase": "failed",
          "strategy": "marker.example.internal",
          "builtType": "System.InvalidOperationException",
          "dataset": "local-lean",
          "symbols": ["MARKERHOST"],
          "resolution": "Minute",
          "startDate": "2013-10-07",
          "endDate": "2013-10-07",
          "sizer": "Quantity",
          "parameters": { "markerParam": "1" },
          "requested": { "symbols": ["MARKERHOST"], "resolution": "Minute", "start": "2013-10-07", "end": "2013-10-07",
                         "cash": "100000", "margin": "1", "sizer": "Quantity", "commission": "0", "slippage": "0",
                         "parameters": { "markerParam": "1" } },
          "effective": { "symbols": "unknown", "resolution": "unknown", "start": "unknown", "end": "unknown",
                         "cash": "unknown", "margin": "unknown", "sizer": "unknown", "commission": "unknown",
                         "slippage": "unknown", "source": "result", "tradedSymbols": "MARKERTRADED",
                         "tradedSymbolsSource": "derived from result events/trades; not the configured universe" },
          "buildAssembly": "home/marker/QuantConnect.Algorithm.CSharp.dll",
          "launchedAssembly": "build/marker.dll",
          "configPath": "config/marker.json",
          "failureReason": "System.InvalidOperationException: home/marker",
          "lastEventSequence": 1,
          "createdUtc": "2026-11-01T00:00:00+00:00",
          "updatedUtc": "2026-11-01T00:00:00+00:00",
          "completedUtc": "2026-11-01T00:01:00+00:00",
          "events": [ { "sequence": 1, "atUtc": "2026-11-01T00:01:00+00:00", "phase": "failed", "level": "warning",
                        "code": "run-unknown-error", "counters": {} } ]
        }
        """;

    private static void WriteOwnedManifest(BacktestRoots roots, string folder, string json)
    {
        var run = Directory.CreateDirectory(Path.Combine(roots.Results, folder)).FullName;
        File.WriteAllText(Path.Combine(run, ".run-owned"), string.Empty);
        File.WriteAllText(Path.Combine(run, "manifest.json"), json);
    }

    private static async Task<bool> LookbackApplicable(BacktestHostFixture host)
    {
        using var descriptor = JsonDocument.Parse(await host.Client.GetStringAsync("/api/strategies/" + Parity));
        var lookback = descriptor.RootElement.GetProperty("parameters").EnumerateArray()
            .First(item => item.GetProperty("name").GetString() == "lookback");
        return lookback.TryGetProperty("applicable", out var applicable)
            ? applicable.GetBoolean()
            : descriptor.RootElement.GetProperty("metadataAvailability").GetString() == StrategyCatalog.MetadataAvailable;
    }

    /// <summary>Polls GET until the run is terminal or in persistence fault; returns that status.</summary>
    private static async Task<string> WaitForSettled(BacktestHostFixture host, string id)
    {
        string status = null;
        await WaitUntil(async () =>
        {
            var response = await host.Client.GetAsync($"/api/runs/{id}");
            if (!response.IsSuccessStatusCode) return false;
            using var view = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            status = view.RootElement.GetProperty("status").GetString();
            return status == "persistence-fault" || RunStatus.IsTerminal(status);
        });
        return status;
    }

    private static async Task<List<string>> ReadFrames(StreamReader reader, Func<List<string>, bool> enough,
        CancellationToken token)
    {
        var frames = new List<string>();
        var current = new StringBuilder();
        while (true)
        {
            var line = await reader.ReadLineAsync(token);
            if (line == null)
            {
                return frames;
            }
            if (line.Length == 0)
            {
                if (current.Length > 0)
                {
                    frames.Add(current.ToString());
                    current.Clear();
                    if (enough(frames)) return frames;
                }
                continue;
            }
            current.Append(line).Append('\n');
        }
    }

    private static long SequenceOf(string frame)
    {
        var line = frame.Split('\n').FirstOrDefault(item => item.StartsWith("id: ", StringComparison.Ordinal));
        return line == null ? 0 : long.Parse(line[4..], CultureInfo.InvariantCulture);
    }

    private static void CopyDirectory(string source, string destination)
    {
        foreach (var directory in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        }
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)), overwrite: true);
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);

    /// <summary>kill(-pgid, 0) succeeds while any member, zombies included, exists.</summary>
    private static bool GroupExists(int group) => kill(-group, 0) == 0 || Marshal.GetLastWin32Error() != 3;

    private static bool Alive(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            var state = stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[0];
            return state is not ("Z" or "X");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void Kill(int pid)
    {
        try
        {
            if (Alive(pid)) Process.GetProcessById(pid).Kill();
        }
        catch (Exception)
        {
        }
    }

    private static async Task StopIfAccepted(BacktestHostFixture host, HttpResponseMessage response, string text)
    {
        if (response.StatusCode == HttpStatusCode.Accepted)
        {
            var id = Id(text);
            await host.PostAsync($"/api/runs/{id}/cancel", new { });
            try
            {
                await BacktestTestSupport.WaitForTerminal(host, id, 60);
            }
            catch (TimeoutException)
            {
            }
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

    private static async Task<string> Sse(BacktestHostFixture host, string id, long lastEventId = 0, int seconds = 10)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/runs/{id}/events");
        if (lastEventId > 0)
        {
            request.Headers.Add("Last-Event-ID", lastEventId.ToString(CultureInfo.InvariantCulture));
        }
        var response = await host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var text = new StringBuilder();
        try
        {
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
            string line;
            while ((line = await reader.ReadLineAsync(timeout.Token)) != null)
            {
                text.Append(line).Append('\n');
            }
        }
        catch (OperationCanceledException)
        {
            // An open stream (nonterminal run) is read until the deadline.
        }
        return text.ToString();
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
            catch (Exception exception) when (exception is IOException or JsonException or HttpRequestException)
            {
            }
            await Task.Delay(25);
        }
        Assert.Fail("condition was not observed within the deadline");
    }

    /// <summary>Bounded observation that may legitimately not happen (old code lacks the hook).</summary>
    private static async Task<bool> TryWaitUntil(Func<Task<bool>> condition, int seconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if (await condition()) return true;
            }
            catch (Exception exception) when (exception is IOException or JsonException or HttpRequestException)
            {
            }
            await Task.Delay(25);
        }
        return false;
    }

    private static void SetProperty(BacktestHostFixture host, string name, object value)
    {
        var coordinator = host.Services.GetService(typeof(RunCoordinator));
        Assert.NotNull(coordinator, "host-owned coordinator seam missing");
        var property = coordinator!.GetType().GetProperty(name);
        Assert.NotNull(property, $"seam '{name}' is missing");
        property!.SetValue(coordinator, value);
    }

    private static (TaskCompletionSource Entered, TaskCompletionSource Release) InstallGate(
        BacktestHostFixture host, string target)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SetProperty(host, "Gate", (Func<string, Task>)(async name =>
        {
            if (string.Equals(name, target, StringComparison.Ordinal))
            {
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
            }
        }));
        return (entered, release);
    }
}
