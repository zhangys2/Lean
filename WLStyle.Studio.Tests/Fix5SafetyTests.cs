using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// P5-B fix round 5 (PR #19 @ 188ccb01a). HTTP, files, processes and reflection-reached seams
/// only, so this file compiles against 188ccb01a and must fail there on behaviour.
/// </summary>
[TestFixture]
public class Fix5SafetyTests
{
    // ---- 1 High: /api/results lists only completed Studio-owned runs -----------------------

    [Test]
    public async Task ResultsListHidesFailedCancelledAndInProgressStudioRuns()
    {
        var roots = BacktestTestSupport.NewScratch("f5-results-list");
        await using var host = await BacktestHostFixture.StartAsync(roots);

        var completedId = await StartAsync(host, BacktestTestSupport.Settings());
        Assert.AreEqual(RunStatus.Completed,
            (await BacktestTestSupport.WaitForTerminal(host, completedId, 60)).Status);

        // Stage Studio-owned folders that still have Lean-shaped JSON so TryImport would succeed
        // without the publish filter (proves the filter, not import failure).
        var failedId = StageOwnedRun(roots.Results, RunStatus.Failed, "launch-failed");
        var cancelledId = StageOwnedRun(roots.Results, RunStatus.Cancelled, "cancelled");
        var inProgressId = await StageInProgressAsync(roots.Results);

        using var list = JsonDocument.Parse(await host.Client.GetStringAsync("/api/results"));
        var ids = list.RootElement.EnumerateArray()
            .Select(entry => entry.GetProperty("id").GetString())
            .ToHashSet(StringComparer.Ordinal);
        Assert.IsTrue(ids.Contains(completedId), "completed Studio run missing from /api/results");
        Assert.IsFalse(ids.Contains(failedId), "failed Studio run was listed as a result");
        Assert.IsFalse(ids.Contains(cancelledId), "cancelled Studio run was listed as a result");
        Assert.IsFalse(ids.Contains(inProgressId), "in-progress Studio run was listed as a result");

        Assert.AreEqual(HttpStatusCode.NotFound,
            (await host.Client.GetAsync("/api/results/" + failedId)).StatusCode,
            "failed Studio run must not open through /api/results/{id}");
        Assert.AreEqual(HttpStatusCode.OK,
            (await host.Client.GetAsync("/api/results/" + completedId)).StatusCode);
    }

    // ---- 2 Medium: Open ESRCH-checks Recovery.ProcessGroup ---------------------------------

    [Test]
    public async Task RestartQuarantinesWhileStoredRecoveryProcessGroupStillExists()
    {
        var roots = BacktestTestSupport.NewScratch("f5-group-restart");
        var overrides = new Dictionary<string, string>
        {
            ["Studio:Backtests:LauncherAssembly"] = "fixtures/zombie-launcher.py",
            ["Studio:Backtests:TeardownMilliseconds"] = "200",
            ["Studio:Backtests:ReapHardCapMilliseconds"] = "1000"
        };
        var host = await BacktestHostFixture.StartAsync(roots, overrides);
        var parent = 0;
        try
        {
            var id = await StartAsync(host, BacktestTestSupport.Settings());
            var run = Path.Combine(roots.Results, id);
            await BacktestTestSupport.WaitForFile(Path.Combine(run, "zombie-parent.pid"), 30);
            await BacktestTestSupport.WaitForFile(Path.Combine(run, "launcher.pid"), 30);
            parent = int.Parse(File.ReadAllText(Path.Combine(run, "zombie-parent.pid")).Trim());
            var group = int.Parse(File.ReadAllText(Path.Combine(run, "launcher.pid")).Trim());
            var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 30);
            Assert.AreEqual(RunStatus.Failed, manifest.Status);
            using (var disk = ReadManifest(roots.Results, id))
            {
                Assert.AreEqual("reap-timeout", disk.RootElement.GetProperty("failureCode").GetString());
                Assert.AreEqual(group, disk.RootElement.GetProperty("recovery").GetProperty("processGroup").GetInt32());
            }
            Assert.IsTrue(GroupExists(group), "fixture precondition: group still has its zombie");

            await host.DisposeAsync();
            host = await BacktestHostFixture.StartAsync(roots, overrides);
            var after = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
            var text = await after.Content.ReadAsStringAsync();
            await StopIfAccepted(host, after, text);
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, after.StatusCode,
                "restart admitted a run while Recovery.ProcessGroup still exists: " + text);
            StringAssert.Contains("reap-timeout", text);
        }
        finally
        {
            if (parent != 0) Kill(parent);
            foreach (var file in Directory.GetFiles(roots.Results, "zombie-parent.pid", SearchOption.AllDirectories))
            {
                Kill(int.Parse(File.ReadAllText(file).Trim()));
            }
            await host.DisposeAsync();
        }
    }

    // ---- 3 Medium: catalog margin matches P5-G / Security leverage ------------------------

    [Test]
    public async Task CatalogMarginIsWiredAsWlMarginFactorMatchingDeclaredFactor()
    {
        var roots = BacktestTestSupport.NewScratch("f5-margin");
        await using var host = await BacktestHostFixture.StartAsync(roots);
        using (var catalog = JsonDocument.Parse(
                   await host.Client.GetStringAsync("/api/strategies/" + BacktestTestSupport.Strategy)))
        {
            var margin = catalog.RootElement.GetProperty("capabilities").EnumerateArray()
                .First(item => item.GetProperty("key").GetString() == SettingKeys.Margin);
            Assert.AreEqual("1", margin.GetProperty("fixedValue").GetString(),
                "catalog margin must declare the factor P5-G will apply");
        }

        var tooLow = BacktestTestSupport.Settings();
        tooLow.MarginFactor = 0.5m;
        var rejected = await host.PostAsync("/api/backtests", tooLow);
        Assert.AreEqual(HttpStatusCode.BadRequest, rejected.StatusCode,
            "Studio must reject margins below 1 (P5-G / WLPortfolioRules)");

        var id = await StartAsync(host, BacktestTestSupport.Settings());
        Assert.AreEqual(RunStatus.Completed, (await BacktestTestSupport.WaitForTerminal(host, id, 60)).Status);
        using var config = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(roots.Results, id, "config", "lean.json")));
        var parameters = config.RootElement.GetProperty("parameters");
        Assert.AreEqual("1", parameters.GetProperty(SettingKeys.Margin).GetString(),
            "runner must pass catalog margin as wl-margin-factor so Security.Leverage matches");
    }

    [Test]
    [Category("RealBacktest")]
    public async Task CatalogMarginMatchesSecurityLeverageOnRealScoreCardRun()
    {
        // P5-G rejects the run when GetLeverage != wl-margin-factor in open and closed sessions.
        // A completed ScoreCard run with catalog margin 1 therefore proves Security.Leverage == 1.
        var roots = BacktestTestSupport.NewScratch("f5-margin-real");
        var dotnet = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".dotnet", "dotnet");
        var overrides = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Studio:Roots:LeanCheckout"] = BacktestTestSupport.RepoRoot,
            ["Studio:Roots:Data"] = Path.Combine(BacktestTestSupport.RepoRoot, "Data"),
            ["Studio:Backtests:LauncherKind"] = "dotnet",
            ["Studio:Backtests:LauncherAssembly"] = "Launcher/bin/Release/QuantConnect.Lean.Launcher.dll",
            ["Studio:Backtests:AlgorithmAssembly"] = "Launcher/bin/Release/QuantConnect.Algorithm.CSharp.dll",
            ["Studio:Backtests:WorkingDirectory"] = "Launcher/bin/Release",
            ["Studio:Backtests:DotnetPath"] = dotnet,
            ["Studio:Backtests:TimeoutSeconds"] = "180"
        };
        await using var host = await BacktestHostFixture.StartAsync(roots, overrides);
        using (var catalog = JsonDocument.Parse(
                   await host.Client.GetStringAsync("/api/strategies/" + BacktestTestSupport.Strategy)))
        {
            var margin = catalog.RootElement.GetProperty("capabilities").EnumerateArray()
                .First(item => item.GetProperty("key").GetString() == SettingKeys.Margin);
            Assert.AreEqual("1", margin.GetProperty("fixedValue").GetString());
        }
        var settings = BacktestTestSupport.Settings();
        settings.MarginFactor = 1m;
        var id = await StartAsync(host, settings);
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 180);
        Assert.AreEqual(RunStatus.Completed, manifest.Status,
            $"P5-G would fail the run if Security.Leverage != catalog margin; code={manifest.FailureCode}");
        using var config = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(roots.Results, id, "config", "lean.json")));
        Assert.AreEqual("1", config.RootElement.GetProperty("parameters").GetProperty(SettingKeys.Margin).GetString());
        Assert.AreEqual(1m, manifest.MarginFactor);
    }

    // ---- 4 Medium: data gate is DataFound, not verified coverage --------------------------

    [Test]
    public void LocalDataGateIsDataFoundNotAVerifiedCoverageClaim()
    {
        Assert.NotNull(typeof(LocalDataCheck).GetProperty("DataFound"),
            "success flag must be DataFound (not a full-coverage claim)");
        Assert.Null(typeof(LocalDataCheck).GetProperty("Verified"),
            "Verified coverage claim must be removed");
        var roots = BacktestTestSupport.NewScratch("f5-datafound");
        var resolver = new RootedPathResolver(roots.Paths);
        var check = LocalDataCatalog.Check(resolver, "SPY", "Minute",
            DateOnly.Parse("2013-10-07"), DateOnly.Parse("2013-10-07"));
        var flag = typeof(LocalDataCheck).GetProperty("DataFound")!.GetValue(check);
        Assert.IsTrue((bool)flag!, "one readable minute trade zip must count as data found");
    }

    // ---- Lows ----------------------------------------------------------------------------

    [Test]
    public async Task ChildEnvironmentIsAllowlistedAndOmitsInjectedHostSecrets()
    {
        Environment.SetEnvironmentVariable("STUDIO_TEST_SECRET", "must-not-reach-child");
        try
        {
            await using var host = await BacktestHostFixture.StartAsync(
                BacktestTestSupport.NewScratch("f5-env"),
                new Dictionary<string, string>
                {
                    ["Studio:Backtests:LauncherAssembly"] = "fixtures/env-launcher.py"
                });
            var id = await StartAsync(host, BacktestTestSupport.Settings());
            Assert.AreEqual(RunStatus.Completed, (await BacktestTestSupport.WaitForTerminal(host, id, 60)).Status);
            using var env = JsonDocument.Parse(
                await File.ReadAllTextAsync(Path.Combine(host.Roots.Results, id, "env.json")));
            var keys = env.RootElement.GetProperty("keys").EnumerateArray().Select(item => item.GetString()).ToHashSet();
            Assert.IsFalse(keys.Contains("STUDIO_TEST_SECRET"), "child inherited a host secret");
            Assert.IsTrue(keys.Contains("PATH"), "allowlisted PATH missing");
            Assert.IsNotEmpty(env.RootElement.GetProperty("TMPDIR").GetString());
            Assert.AreEqual(id, env.RootElement.GetProperty("STUDIO_RUN_ID").GetString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("STUDIO_TEST_SECRET", null);
        }
    }

    [Test]
    public void WorkspaceNavigationHasNoBacktestLink()
    {
        // PR4: the old shell top bar this pinned is removed and /backtest/ now redirects to
        // /workspace/ (covered by StudioHomePageTests); the kept pages must not link back to it.
        foreach (var page in new[] { "workspace/index.html", "history/index.html", "optimizer/index.html" })
        {
            var html = File.ReadAllText(Path.Combine(BacktestTestSupport.RepoRoot,
                "WLStyle.Studio", "wwwroot", page));
            StringAssert.DoesNotContain("backtest", html.ToLowerInvariant(), page);
        }
    }

    [Test]
    public void PersistenceFaultIsASettledTerminalStatusInTheWorkspacePage()
    {
        // PR4: the backtest page this pinned is removed; the workspace home page keeps the same
        // terminal-status set for its active-run poll.
        var js = File.ReadAllText(Path.Combine(BacktestTestSupport.RepoRoot,
            "WLStyle.Studio", "wwwroot", "workspace", "workspace.js"));
        StringAssert.Contains("persistence-fault", js);
        StringAssert.IsMatch(@"TerminalStatuses\s*=\s*new Set\([^)]*persistence-fault", js);
    }

    // ---- helpers -------------------------------------------------------------------------

    private static async Task<string> StageInProgressAsync(string resultsRoot)
    {
        var id = StageOwnedRun(resultsRoot, RunStatus.Running, "none", terminal: false);
        var run = Path.Combine(resultsRoot, id);
        await File.WriteAllTextAsync(Path.Combine(run, "summary.json"),
            """{"State":{"Status":"Running","StartTime":"2013-10-07T00:00:00Z"},"Statistics":{},"RuntimeStatistics":{}}""");
        await File.WriteAllTextAsync(Path.Combine(run, "result.json"),
            """{"RollingWindow":{},"Charts":{},"orders":{},"profitLoss":{},"statistics":{},"runtimeStatistics":{},"algorithmConfiguration":{"startDate":"10/07/2013 00:00:00","endDate":"10/07/2013 23:59:59","accountCurrency":"USD"}}""");
        return id;
    }

    private static string StageOwnedRun(string resultsRoot, string status, string failureCode, bool terminal = true)
    {
        var id = "run-fix5-" + status + "-" + Guid.NewGuid().ToString("N")[..8];
        var strategy = BacktestTestSupport.Strategy;
        var run = Path.Combine(resultsRoot, id);
        Directory.CreateDirectory(run);
        File.WriteAllText(Path.Combine(run, ".run-owned"), "");
        var completedUtc = terminal ? ",\"completedUtc\": \"2026-11-01T00:01:00+00:00\"" : "";
        File.WriteAllText(Path.Combine(run, "manifest.json"),
            "{\n" +
            $"  \"id\": \"{id}\",\n" +
            $"  \"status\": \"{status}\",\n" +
            $"  \"phase\": \"{status}\",\n" +
            $"  \"strategy\": \"{strategy}\",\n" +
            "  \"dataset\": \"local-lean\",\n" +
            "  \"symbols\": [\"SPY\"],\n" +
            "  \"resolution\": \"Minute\",\n" +
            "  \"startDate\": \"2013-10-07\",\n" +
            "  \"endDate\": \"2013-10-07\",\n" +
            "  \"startingCapital\": 100000,\n" +
            "  \"marginFactor\": 1,\n" +
            "  \"sizer\": \"Quantity\",\n" +
            "  \"commissionPerShare\": 0,\n" +
            "  \"slippagePercent\": 0,\n" +
            "  \"parameters\": {},\n" +
            $"  \"failureCode\": \"{failureCode}\",\n" +
            $"  \"failureReason\": \"{failureCode}\",\n" +
            "  \"buildDigest\": \"sha256:fix5\",\n" +
            $"  \"builtType\": \"{strategy}\",\n" +
            "  \"createdUtc\": \"2026-11-01T00:00:00+00:00\",\n" +
            "  \"updatedUtc\": \"2026-11-01T00:01:00+00:00\"" + completedUtc + ",\n" +
            "  \"events\": [],\n" +
            "  \"lastEventSequence\": 0,\n" +
            "  \"eventsDropped\": 0,\n" +
            "  \"schemaVersion\": 1\n" +
            "}\n");
        if (status is RunStatus.Failed or RunStatus.Cancelled)
        {
            File.WriteAllText(Path.Combine(run, "summary.json"),
                """{"State":{"Status":"Completed","StartTime":"2013-10-07T00:00:00Z","EndTime":"2013-10-07T01:00:00Z"},"Statistics":{"Net Profit":"0"},"RuntimeStatistics":{}}""");
            File.WriteAllText(Path.Combine(run, "result.json"),
                """{"RollingWindow":{},"charts":{},"orders":{},"profitLoss":{},"statistics":{"Net Profit":"0"},"runtimeStatistics":{},"algorithmConfiguration":{"startDate":"10/07/2013 00:00:00","endDate":"10/07/2013 23:59:59","accountCurrency":"USD"}}""");
        }
        return id;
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

    private static async Task<string> StartAsync(BacktestHostFixture host, BacktestSettings settings)
    {
        var response = await host.PostAsync("/api/backtests", settings);
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, text);
        return Id(text);
    }

    private static string Id(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("id").GetString()!;
    }

    private static JsonDocument ReadManifest(string results, string id) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(results, id, "manifest.json")));

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);

    /// <summary>Uses ChildProcess.GroupExists when present; otherwise the literal ESRCH probe.</summary>
    private static bool GroupExists(int pgid)
    {
        var method = typeof(ChildProcess).GetMethod("GroupExists", BindingFlags.Public | BindingFlags.Static);
        if (method != null)
        {
            return (bool)method.Invoke(null, new object[] { pgid })!;
        }
        if (pgid <= 1) return false;
        return kill(-pgid, 0) == 0 || Marshal.GetLastWin32Error() != 3;
    }

    private static void Kill(int pid)
    {
        if (pid <= 1) return;
        try { kill(pid, 9); } catch (Exception) { }
    }
}
