using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// P5-B fix round 1. These tests use only HTTP, JSON, filesystem and reflection surfaces that
/// exist on the reviewed commit, so each one fails behaviourally (or on a missing seam) there.
/// </summary>
[TestFixture]
public class Fix1SafetyTests
{
    [Test]
    public async Task H1_NonApplicableSettingIsRejected()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("h1-reject"));
        var settings = BacktestTestSupport.Settings();
        // Resolution stays non-applicable (no engine counterpart); base dates are now editable.
        settings.Resolution = "Daily";
        var response = await host.PostAsync("/api/backtests", settings);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(body.RootElement.GetProperty("errors").EnumerateArray().Any(error =>
            error.GetProperty("field").GetString() == "resolution"
            && error.GetProperty("message").GetString()!.Contains("P5-G", StringComparison.Ordinal)));
    }

    [Test]
    public async Task H1_ManifestRecordsRequestedAndEffectiveSeparately()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("h1-effective"));
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 60);
        using var document = JsonDocument.Parse(await Json(host, id));
        var root = document.RootElement;
        Assert.IsTrue(root.TryGetProperty("requested", out var requested), "requested settings missing");
        Assert.IsTrue(root.TryGetProperty("effective", out var effective), "effective settings missing");
        Assert.AreEqual("2013-10-07", requested.GetProperty("start").GetString());
        Assert.AreEqual("2013-10-07", effective.GetProperty("start").GetString());
        Assert.AreEqual("100000", effective.GetProperty("cash").GetString());
        Assert.AreEqual("result", effective.GetProperty("source").GetString());
        Assert.AreEqual(RunStatus.Completed, manifest.Status);
    }

    [Test]
    public async Task H2_CancelBeforeLaunchPreventsAnyChild()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("h2-prelaunch"));
        var (entered, release) = await InstallGate(host, "prelaunch");
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var cancel = await host.PostAsync($"/api/runs/{id}/cancel", new { });
        Assert.AreEqual(HttpStatusCode.Accepted, cancel.StatusCode);
        release.TrySetResult();
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 30);
        Assert.AreEqual(RunStatus.Cancelled, manifest.Status);
        Assert.IsFalse(File.Exists(Path.Combine(host.Roots.Results, id, "ready")), "child was launched after cancel");
        Assert.IsEmpty(ProcessIds(id), "a child process exists after prelaunch cancel");
    }

    [Test]
    public async Task H2_CancelWinsOverCompletionCommit()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("h2-commit"));
        var (entered, release) = await InstallGate(host, "precommit");
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var cancel = await host.PostAsync($"/api/runs/{id}/cancel", new { });
        Assert.AreEqual(HttpStatusCode.Accepted, cancel.StatusCode);
        release.TrySetResult();
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 30);
        Assert.AreEqual(RunStatus.Cancelled, manifest.Status);
        using var document = JsonDocument.Parse(await Json(host, id));
        Assert.AreEqual("cancelled", document.RootElement.GetProperty("failureCode").GetString());
        Assert.IsEmpty(document.RootElement.GetProperty("resultId").GetString() ?? string.Empty);
    }

    [Test]
    public async Task H2_CancelAfterTerminalReturnsConflictWithFinalState()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("h2-late"));
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        await BacktestTestSupport.WaitForTerminal(host, id, 60);
        var cancel = await host.PostAsync($"/api/runs/{id}/cancel", new { });
        Assert.AreEqual(HttpStatusCode.Conflict, cancel.StatusCode);
        using var document = JsonDocument.Parse(await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual("already-terminal", document.RootElement.GetProperty("error").GetString());
        Assert.AreEqual(RunStatus.Completed, document.RootElement.GetProperty("status").GetString());
    }

    [Test]
    public async Task H3_ParentExitsFirstWithInheritedPipeIsKilledOnCancel()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("h3-parent"),
            new Dictionary<string, string>
            {
                ["Studio:Backtests:LauncherAssembly"] = "fixtures/gate-launcher.py",
                ["Studio:Backtests:TimeoutSeconds"] = "90",
                ["Studio:Backtests:TeardownMilliseconds"] = "300"
            });
        var (entered, release) = await InstallGate(host, "postexit");
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        var runDirectory = Path.Combine(host.Roots.Results, id);
        await BacktestTestSupport.WaitForFile(Path.Combine(runDirectory, "ready"));
        var launcher = int.Parse((await File.ReadAllTextAsync(Path.Combine(runDirectory, "launcher.pid"))).Trim());
        var grandchild = int.Parse((await File.ReadAllTextAsync(Path.Combine(runDirectory, "grandchild.pid"))).Trim());
        Assert.AreNotEqual(launcher, grandchild);
        File.WriteAllText(Path.Combine(runDirectory, "parent-first"), "1");
        File.WriteAllText(Path.Combine(runDirectory, "release"), "1");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
        // The worker reaches postexit only after the whole tree, including the pipe holder, is gone.
        await AssertProcessGone(launcher);
        await AssertProcessGone(grandchild);
        var cancel = await host.PostAsync($"/api/runs/{id}/cancel", new { });
        Assert.AreEqual(HttpStatusCode.Accepted, cancel.StatusCode);
        release.TrySetResult();
        Assert.AreEqual(RunStatus.Cancelled, (await BacktestTestSupport.WaitForTerminal(host, id, 20)).Status);
    }

    [Test]
    public async Task H3_TimeoutBoundsTeardownWhenDescendantHoldsThePipe()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("h3-timeout"),
            new Dictionary<string, string>
            {
                ["Studio:Backtests:LauncherAssembly"] = "fixtures/gate-launcher.py",
                ["Studio:Backtests:TimeoutSeconds"] = "2"
            });
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        var runDirectory = Path.Combine(host.Roots.Results, id);
        await BacktestTestSupport.WaitForFile(Path.Combine(runDirectory, "ready"));
        var launcher = int.Parse((await File.ReadAllTextAsync(Path.Combine(runDirectory, "launcher.pid"))).Trim());
        var grandchild = int.Parse((await File.ReadAllTextAsync(Path.Combine(runDirectory, "grandchild.pid"))).Trim());
        // No release: the root keeps running and the grandchild keeps the pipes until the timeout.
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 30);
        Assert.AreEqual(RunStatus.Failed, manifest.Status);
        using var document = JsonDocument.Parse(await Json(host, id));
        Assert.AreEqual("timeout", document.RootElement.GetProperty("failureCode").GetString());
        await AssertProcessGone(launcher);
        await AssertProcessGone(grandchild);
    }

    [Test]
    public async Task H4_ConfigIsAllowlistedAndUsesFullyQualifiedType()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("h4-config"));
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        await BacktestTestSupport.WaitForTerminal(host, id, 60);
        using var manifest = JsonDocument.Parse(await Json(host, id));
        var configPath = manifest.RootElement.GetProperty("configPath").GetString();
        using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(host.Roots.Results, id, configPath!)));
        var root = config.RootElement;
        Assert.IsFalse(root.TryGetProperty("environments", out _));
        Assert.IsFalse(root.TryGetProperty("api-access-token", out _));
        Assert.IsFalse(root.TryGetProperty("job-user-id", out _));
        Assert.AreEqual(BacktestTestSupport.Strategy, root.GetProperty("algorithm-type-name").GetString());
        Assert.AreEqual(Path.Combine(host.Roots.Results, id, "storage"),
            root.GetProperty("object-store-root").GetString());
    }

    [Test]
    public async Task H5_RawMarkersNeverReachJsonOrSseButStayOnDisk()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("h5-redact"),
            new Dictionary<string, string>
            {
                ["Studio:Backtests:LauncherAssembly"] = "fixtures/marker-launcher.py"
            });
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        await BacktestTestSupport.WaitForTerminal(host, id, 60);
        var json = await Json(host, id);
        var sse = await Sse(host, id);
        foreach (var marker in new[]
                 {
                     "marker-fake-hostname.example.internal", "marker-home-prefix",
                     "marker-fake-secret-credential-1234"
                 })
        {
            Assert.IsFalse(json.Contains(marker, StringComparison.Ordinal), "marker leaked into JSON: " + marker);
            Assert.IsFalse(sse.Contains(marker, StringComparison.Ordinal), "marker leaked into SSE: " + marker);
        }
        var raw = await File.ReadAllTextAsync(Path.Combine(host.Roots.Results, id, "stdout.log"))
                  + await File.ReadAllTextAsync(Path.Combine(host.Roots.Results, id, "stderr.log"));
        StringAssert.Contains("marker-fake-hostname.example.internal", raw, "raw log must remain on disk");
    }

    [Test]
    public async Task M1_SecondHostOnSameResultsRootFailsFast()
    {
        var roots = BacktestTestSupport.NewScratch("m1-lease");
        await using var first = await BacktestHostFixture.StartAsync(roots);
        Assert.ThrowsAsync<IOException>(async () => await BacktestHostFixture.StartAsync(roots));
    }

    [Test]
    public async Task M1_HostShutdownCancelsAndReapsActiveRun()
    {
        var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("m1-shutdown"),
            new Dictionary<string, string>
            {
                ["Studio:Backtests:LauncherAssembly"] = "fixtures/hang-launcher.py"
            });
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        var runDirectory = Path.Combine(host.Roots.Results, id);
        await BacktestTestSupport.WaitForFile(Path.Combine(runDirectory, "hang.pid"));
        var grandchild = int.Parse((await File.ReadAllTextAsync(Path.Combine(runDirectory, "hang.pid"))).Trim());
        var launcher = ProcessIds(id).FirstOrDefault();
        await host.DisposeAsync();
        Assert.NotZero(launcher);
        await AssertProcessGone(launcher);
        await AssertProcessGone(grandchild);
    }

    [Test]
    public async Task M2_MultibyteOutputIsCappedByBytes()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("m2-bytes"),
            new Dictionary<string, string>
            {
                ["Studio:Backtests:LauncherAssembly"] = "fixtures/unicode-launcher.py",
                ["Studio:Backtests:MaxLogBytes"] = "1024"
            });
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        await BacktestTestSupport.WaitForTerminal(host, id, 60);
        var bytes = new FileInfo(Path.Combine(host.Roots.Results, id, "stdout.log")).Length;
        Assert.LessOrEqual(bytes, 1024L, "actual bytes written exceeded the configured byte cap");
    }

    [Test]
    public async Task M3_ForeignOutRootManifestLinkDoesNotBreakListing()
    {
        var roots = BacktestTestSupport.NewScratch("m3-foreign");
        var outside = Path.Combine(Directory.GetParent(roots.Results)!.FullName, "outside-manifest");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "manifest.json"), "{}");
        Directory.CreateSymbolicLink(Path.Combine(roots.Results, "foreign"), outside);
        await using var host = await BacktestHostFixture.StartAsync(roots);
        var response = await host.Client.GetAsync("/api/runs");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsFalse(document.RootElement.EnumerateArray().Any(item =>
            item.GetProperty("id").GetString() == "foreign"));
    }

    [Test]
    public async Task M4_EmptyMinuteFolderIsRejectedButRealDailyArchiveIsAccepted()
    {
        var roots = BacktestTestSupport.NewScratch("m4-data");
        var emptyMinute = Path.Combine(roots.Data, "equity", "usa", "minute", "spy");
        foreach (var file in Directory.GetFiles(emptyMinute))
        {
            File.Delete(file);
        }
        await using var host = await BacktestHostFixture.StartAsync(roots);
        var empty = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
        Assert.AreEqual(HttpStatusCode.BadRequest, empty.StatusCode,
            "an empty minute folder must not count as local data");

        var realRoots = BacktestTestSupport.NewScratch("m4-real");
        await using var realHost = await BacktestHostFixture.StartAsync(realRoots,
            new Dictionary<string, string>
            {
                ["Studio:Roots:Data"] = Path.Combine(BacktestTestSupport.RepoRoot, "Data"),
                ["Studio:Backtests:LauncherAssembly"] = "fixtures/complete-launcher.py"
            });
        var daily = BacktestTestSupport.Settings(BacktestTestSupport.ParityStrategy);
        daily.Symbols = new[] { "SPY", "QQQ", "IWM" };
        daily.Resolution = "Daily";
        daily.StartDate = "2010-01-01";
        daily.EndDate = "2020-12-31";
        var accepted = await realHost.PostAsync("/api/backtests", daily);
        Assert.AreEqual(HttpStatusCode.Accepted, accepted.StatusCode,
            await accepted.Content.ReadAsStringAsync());
        var id = Id(await accepted.Content.ReadAsStringAsync());
        await realHost.PostAsync($"/api/runs/{id}/cancel", new { });
        await BacktestTestSupport.WaitForTerminal(realHost, id, 30);
    }

    [Test]
    public async Task M5_SidecarBoundToAnotherStrategyIsIgnored()
    {
        var roots = BacktestTestSupport.NewScratch("m5-binding");
        const string sma = "QuantConnect.Algorithm.CSharp.WLStyle.SmaCrossWLStyle";
        var sidecar = Path.Combine(roots.Strategy, sma + ".parameter-export.json");
        await File.WriteAllTextAsync(sidecar,
            "{\"strategy\":\"Some.Other.Strategy\",\"parameters\":[{\"name\":\"Fast\",\"type\":\"int\",\"min\":5,\"max\":15,\"step\":1}]}");
        await using var host = await BacktestHostFixture.StartAsync(roots);
        var settings = BacktestTestSupport.Settings(sma);
        settings.EndDate = "2013-10-11";
        settings.Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["Fast"] = "10" };
        var response = await host.PostAsync("/api/backtests", settings);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode,
            "a sidecar for another strategy must not enable parameter overrides");
    }

    [Test]
    public async Task M6_UnknownEventStreamIdIsRejectedBeforeStreaming()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("m6-unknown"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var response = await host.Client.GetAsync("/api/runs/no-such-run/events", timeout.Token);
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Test]
    public async Task M6_ReconnectAfterCompletionReceivesOneTerminalFrame()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("m6-reconnect"));
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 60);
        using var document = JsonDocument.Parse(await Json(host, id));
        var last = document.RootElement.GetProperty("events").EnumerateArray()
            .Select(item => item.GetProperty("sequence").GetInt64()).DefaultIfEmpty(0).Max();
        var sse = await Sse(host, id, last);
        Assert.AreEqual(1, sse.Split("event: terminal", StringSplitOptions.None).Length - 1);
        Assert.AreEqual(0, sse.Split("event: phase", StringSplitOptions.None).Length - 1,
            "reconnect must not replay old phases");
        Assert.AreEqual(RunStatus.Completed, manifest.Status);
    }

    [Test]
    public async Task M7_CorruptResultFailsBeforePublishingACompletedLink()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("m7-corrupt"),
            new Dictionary<string, string>
            {
                ["Studio:Backtests:LauncherAssembly"] = "fixtures/corrupt-launcher.py"
            });
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 60);
        Assert.AreEqual(RunStatus.Failed, manifest.Status);
        using var document = JsonDocument.Parse(await Json(host, id));
        Assert.AreEqual("result-missing", document.RootElement.GetProperty("failureCode").GetString());
        Assert.IsEmpty(document.RootElement.GetProperty("resultId").GetString() ?? string.Empty);
    }

    [Test]
    public async Task M8_ManifestNamesTheConfiguredBuildAndTypeActuallyRun()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("m8-identity"));
        var id = await StartAsync(host, BacktestTestSupport.Settings());
        await BacktestTestSupport.WaitForTerminal(host, id, 60);
        using var document = JsonDocument.Parse(await Json(host, id));
        var root = document.RootElement;
        StringAssert.StartsWith("sha256:", root.GetProperty("buildDigest").GetString());
        Assert.AreEqual("fixtures/QuantConnect.Algorithm.CSharp.dll", root.GetProperty("buildAssembly").GetString());
        Assert.AreEqual(BacktestTestSupport.Strategy, root.GetProperty("builtType").GetString());
        Assert.AreEqual("unavailable", root.GetProperty("sourceRevision").GetString());
    }

    [Test]
    public void L1_FrontEndGuardsAgainstStalePolls()
    {
        // PR4: the backtest page this pinned is removed. The workspace home page guards its
        // active-run poll the same way: after every await it re-checks the session generation
        // and the active run's identity, and a stale answer never paints (proven end-to-end by
        // the late-answers and poll-failures browser scenarios).
        var script = File.ReadAllText(Path.Combine(BacktestTestSupport.RepoRoot,
            "WLStyle.Studio", "wwwroot", "workspace", "workspace.js"));
        StringAssert.Contains("isSessionCurrent(sessionGeneration)", script);
        StringAssert.Contains("state.activeRun.id !== runId", script);
        StringAssert.Contains("runSelectionSequence", script);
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

    private static async Task<string> Sse(BacktestHostFixture host, string id, long lastEventId = 0)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/runs/{id}/events");
        if (lastEventId > 0)
        {
            request.Headers.Add("Last-Event-ID", lastEventId.ToString(CultureInfo.InvariantCulture));
        }
        var response = await host.Client.SendAsync(request, timeout.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(timeout.Token);
    }

    private static async Task<(TaskCompletionSource Entered, TaskCompletionSource Release)> InstallGate(
        BacktestHostFixture host, string target)
    {
        var coordinator = host.Services.GetService(typeof(RunCoordinator));
        Assert.NotNull(coordinator, "host-owned coordinator seam missing");
        var property = coordinator!.GetType().GetProperty("Gate");
        Assert.NotNull(property, "deterministic gate seam missing");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<string, Task> gate = async name =>
        {
            if (string.Equals(name, target, StringComparison.Ordinal))
            {
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
            }
        };
        property!.SetValue(coordinator, gate);
        return (entered, release);
    }

    private static IReadOnlyList<int> ProcessIds(string runId)
    {
        var marker = Encoding.UTF8.GetBytes("STUDIO_RUN_ID=" + runId);
        var ids = new List<int>();
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), out var pid) || pid <= 1 || pid == Environment.ProcessId)
            {
                continue;
            }
            try
            {
                var bytes = File.ReadAllBytes(Path.Combine(directory, "environ"));
                if (Contains(bytes, marker))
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

    private static bool Contains(byte[] haystack, byte[] needle)
    {
        for (var start = 0; start <= haystack.Length - needle.Length; start++)
        {
            var found = true;
            for (var index = 0; index < needle.Length; index++)
            {
                if (haystack[start + index] != needle[index]) { found = false; break; }
            }
            if (found) return true;
        }
        return false;
    }

    private static async Task AssertProcessGone(int pid)
    {
        var deadline = DateTime.UtcNow.AddSeconds(12);
        while (DateTime.UtcNow < deadline)
        {
            var stat = "/proc/" + pid + "/stat";
            if (!File.Exists(stat))
            {
                return;
            }
            var state = File.ReadAllText(stat).Split(')').Last().TrimStart().Split(' ')[0];
            if (state == "Z")
            {
                await Task.Delay(20);
                continue;
            }
            Assert.Fail($"process {pid} is still alive");
        }
        Assert.Fail($"process {pid} was not reaped");
    }
}
