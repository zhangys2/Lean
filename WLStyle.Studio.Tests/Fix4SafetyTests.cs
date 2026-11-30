using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text.Json;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// P5-B fix round 4 (PR #19). HTTP, files, processes and reflection-reached seams only, so
/// this file compiles against 9d8d939d3 and must fail there on behaviour.
/// </summary>
[TestFixture]
public class Fix4SafetyTests
{
    private const string Parity = BacktestTestSupport.ParityStrategy;

    // ---- 1: root pidfd failure is owned teardown, not ordinary launch-failed ---------------

    [Test]
    public async Task RootPidfdFailureWithForkedDescendantKeepsAdmissionUntilMarkerGone()
    {
        var roots = BacktestTestSupport.NewScratch("f4-root-pidfd");
        var overrides = new Dictionary<string, string>
        {
            ["Studio:Backtests:LauncherAssembly"] = "fixtures/fork-before-pidfd-launcher.py",
            ["Studio:Backtests:TeardownMilliseconds"] = "200",
            ["Studio:Backtests:ReapHardCapMilliseconds"] = "1000"
        };
        var host = await BacktestHostFixture.StartAsync(roots, overrides);
        var escaped = 0;
        try
        {
            // root-pidfd: fail the root handle after the fork is visible.
            // pidfd-open: no bare-PID fallback may signal the marked descendant either.
            SetProperty(host, "ProcessFault", (Func<string, bool>)(name =>
            {
                if (name == "pidfd-open") return true;
                if (name != "root-pidfd") return false;
                var deadline = DateTime.UtcNow.AddSeconds(30);
                while (DateTime.UtcNow < deadline)
                {
                    foreach (var file in Directory.GetFiles(roots.Results, "escaped.pid", SearchOption.AllDirectories))
                    {
                        if (int.TryParse(File.ReadAllText(file).Trim(), out var pid) && Alive(pid))
                        {
                            return true;
                        }
                    }
                    Thread.Sleep(20);
                }
                return true;
            }));
            var id = await StartAsync(host, BacktestTestSupport.Settings());
            Assert.AreEqual("failed", await WaitForSettled(host, id, 60));
            using (var view = JsonDocument.Parse(await Json(host, id)))
            {
                Assert.AreEqual("reap-timeout", view.RootElement.GetProperty("failureCode").GetString(),
                    "root-pidfd failure with a live descendant must quarantine, not ordinary launch-failed");
            }
            var escapedPath = Path.Combine(roots.Results, id, "escaped.pid");
            await BacktestTestSupport.WaitForFile(escapedPath, 5);
            escaped = int.Parse(File.ReadAllText(escapedPath).Trim());
            Assert.IsTrue(Alive(escaped), "fixture precondition: descendant must survive root-handle fault");

            var next = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
            var text = await next.Content.ReadAsStringAsync();
            await StopIfAccepted(host, next, text);
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, next.StatusCode,
                "a second run was admitted while the forked descendant lives: " + text);
            StringAssert.Contains("reap-timeout", text);
        }
        finally
        {
            if (escaped != 0) Kill(escaped);
            foreach (var file in Directory.GetFiles(roots.Results, "escaped.pid", SearchOption.AllDirectories))
            {
                Kill(int.Parse(File.ReadAllText(file).Trim()));
            }
            await host.DisposeAsync();
        }
    }

    // ---- 2: nondurable reap-timeout still fail-closes on restart ---------------------------

    [Test]
    public async Task ReapTimeoutPersistenceFaultFailClosesOnRestartUntilMarkerGone()
    {
        var roots = BacktestTestSupport.NewScratch("f4-reap-persist");
        var overrides = new Dictionary<string, string>
        {
            ["Studio:Backtests:LauncherAssembly"] = "fixtures/stubborn-launcher.py",
            ["Studio:Backtests:TeardownMilliseconds"] = "200",
            ["Studio:Backtests:ReapHardCapMilliseconds"] = "1000"
        };
        var host = await BacktestHostFixture.StartAsync(roots, overrides);
        var escaped = 0;
        try
        {
            var pidfdArmed = false;
            var writeArmed = false;
            SetProperty(host, "ProcessFault", (Func<string, bool>)(name =>
                Volatile.Read(ref pidfdArmed) && name == "pidfd-open"));
            SetProperty(host, "PersistFault", (Func<string, bool>)(name =>
                Volatile.Read(ref writeArmed) && name == "write"));
            var id = await StartAsync(host, BacktestTestSupport.Settings());
            var run = Path.Combine(roots.Results, id);
            await BacktestTestSupport.WaitForFile(Path.Combine(run, "ready"), 30);
            escaped = int.Parse(File.ReadAllText(Path.Combine(run, "escaped.pid")).Trim());
            Volatile.Write(ref pidfdArmed, true);
            Volatile.Write(ref writeArmed, true);
            await host.PostAsync($"/api/runs/{id}/cancel", new { });
            Assert.AreEqual("persistence-fault", await WaitForSettled(host, id, 60),
                "reap-timeout with a refused terminal write must keep the slot");
            using (var disk = ReadManifest(roots.Results, id))
            {
                Assert.IsFalse(RunStatus.IsTerminal(disk.RootElement.GetProperty("status").GetString()),
                    "a refused terminal write must leave a nonterminal on-disk manifest");
                Assert.IsFalse(disk.RootElement.TryGetProperty("recovery", out var recovery)
                               && recovery.ValueKind == JsonValueKind.Object,
                    "Recovery must not be durable after a refused write");
            }
            Assert.IsTrue(Alive(escaped), "escaped member must still carry the run marker");

            await host.DisposeAsync();
            host = await BacktestHostFixture.StartAsync(roots, overrides);
            var afterRestart = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
            var afterText = await afterRestart.Content.ReadAsStringAsync();
            await StopIfAccepted(host, afterRestart, afterText);
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, afterRestart.StatusCode,
                "restart admitted a run while a live marker remained without durable Recovery: " + afterText);
            StringAssert.Contains("reap-timeout", afterText);

            var escapedPid = escaped;
            Kill(escaped);
            escaped = 0;
            await WaitUntil(() => Task.FromResult(!Alive(escapedPid)));
            await host.DisposeAsync();
            host = await BacktestHostFixture.StartAsync(roots, overrides);
            var resolved = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
            Assert.AreEqual(HttpStatusCode.Accepted, resolved.StatusCode,
                "quarantine must lift once the marker is gone");
            await StopIfAccepted(host, resolved, await resolved.Content.ReadAsStringAsync());
        }
        finally
        {
            if (escaped != 0) Kill(escaped);
            foreach (var file in Directory.GetFiles(roots.Results, "escaped.pid", SearchOption.AllDirectories))
            {
                Kill(int.Parse(File.ReadAllText(file).Trim()));
            }
            await host.DisposeAsync();
        }
    }

    // ---- 3: nondurable pre-worker failure retains fault state ------------------------------

    [Test]
    public async Task NondurablePreWorkerFailureKeepsPersistenceFaultAndRefusesNextStart()
    {
        var roots = BacktestTestSupport.NewScratch("f4-preworker");
        await using var host = await BacktestHostFixture.StartAsync(roots);
        var armed = false;
        // Arm only at the terminal commit seam so Create's durable write still succeeds.
        SetProperty(host, "LockedGate", (Action<string>)(name =>
        {
            if (name == "commit") Volatile.Write(ref armed, true);
        }));
        SetProperty(host, "PersistFault", (Func<string, bool>)(name =>
            Volatile.Read(ref armed) && name == "write"));
        var (entered, release) = InstallGate(host, "admit");
        var startTask = host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // Change the configured build after catalog digest was taken, before SnapshotBuild.
        var assembly = Path.Combine(roots.Lean, "fixtures", "QuantConnect.Algorithm.CSharp.dll");
        await File.AppendAllTextAsync(assembly, "fix4-preworker-digest-change");
        release.TrySetResult();
        using var response = await startTask;
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode, "expected build-changed: " + body);
        StringAssert.Contains("build-changed", body);
        using var idDoc = JsonDocument.Parse(body);
        var id = idDoc.RootElement.GetProperty("id").GetString();
        Assert.IsFalse(string.IsNullOrEmpty(id));

        using (var view = JsonDocument.Parse(await Json(host, id!)))
        {
            Assert.AreEqual("persistence-fault", view.RootElement.GetProperty("status").GetString(),
                "a nondurable pre-worker failure must not appear as queued/empty");
        }
        var next = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
        var nextText = await next.Content.ReadAsStringAsync();
        await StopIfAccepted(host, next, nextText);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, next.StatusCode,
            "next start was admitted after a nondurable pre-worker failure: " + nextText);
        StringAssert.Contains("persistence-fault", nextText);
    }

    // ---- 4 / M5: sidecar type must match declared AddParameter type ------------------------

    [Test]
    public async Task M5_SidecarTypeMismatchLeavesParameterRangeUnavailable()
    {
        var roots = BacktestTestSupport.NewScratch("f4-m5-type");
        var digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(
            Path.Combine(roots.Lean, "fixtures", "QuantConnect.Algorithm.CSharp.dll")))).ToLowerInvariant();
        // Declared lookback is decimal; a stale sidecar claiming int must not enable the range.
        File.WriteAllText(Path.Combine(roots.Strategy, Parity + ".parameter-export.json"),
            "{ \"strategy\": \"" + Parity + "\", \"buildHash\": \"" + digest + "\", \"parameters\": ["
            + "{ \"name\": \"lookback\", \"type\": \"int\", \"default\": 20, \"min\": 10, \"max\": 40, \"step\": 10 },"
            + "{ \"name\": \"riskPct\", \"type\": \"decimal\", \"default\": 2, \"min\": 1, \"max\": 3, \"step\": 1 } ] }");
        await using var host = await BacktestHostFixture.StartAsync(roots);
        using (var catalog = JsonDocument.Parse(await host.Client.GetStringAsync("/api/strategies/" + Parity)))
        {
            var parameters = catalog.RootElement.GetProperty("parameters").EnumerateArray()
                .ToDictionary(item => item.GetProperty("name").GetString()!, item => item);
            Assert.IsFalse(parameters["lookback"].GetProperty("applicable").GetBoolean(),
                "a type-mismatched sidecar enabled lookback");
            Assert.IsTrue(parameters["riskPct"].GetProperty("applicable").GetBoolean(),
                "a correctly typed export should still bind");
        }
        var settings = ParitySettings();
        settings.Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["lookback"] = "20" };
        var response = await host.PostAsync("/api/backtests", settings);
        var text = await response.Content.ReadAsStringAsync();
        await StopIfAccepted(host, response, text);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode,
            "an override was accepted for a type-mismatched parameter: " + text);
    }

    // ---- helpers ---------------------------------------------------------------------------

    private static BacktestSettings ParitySettings()
    {
        var settings = BacktestTestSupport.Settings(Parity);
        settings.Symbols = new[] { "SPY", "QQQ", "IWM" };
        settings.Resolution = "Daily";
        settings.StartDate = "2010-01-01";
        settings.EndDate = "2020-12-31";
        return settings;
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

    private static async Task<string> Json(BacktestHostFixture host, string id) =>
        await host.Client.GetStringAsync($"/api/runs/{id}");

    private static JsonDocument ReadManifest(string results, string id) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(results, id, "manifest.json")));

    private static async Task<string> WaitForSettled(BacktestHostFixture host, string id, int seconds = 30)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            using var view = JsonDocument.Parse(await Json(host, id));
            var status = view.RootElement.GetProperty("status").GetString();
            if (status == "persistence-fault" || RunStatus.IsTerminal(status))
            {
                return status!;
            }
            await Task.Delay(50);
        }
        Assert.Fail("run did not settle");
        return "";
    }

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

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);

    private static bool Alive(int pid)
    {
        if (pid <= 1) return false;
        try
        {
            return kill(pid, 0) == 0 || Marshal.GetLastWin32Error() != 3;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void Kill(int pid)
    {
        if (pid <= 1) return;
        try { kill(pid, 9); } catch (Exception) { }
    }
}
