using System.Net;
using System.Text.Json;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// J3-ENGINE-DIAG: only a narrow allowlist of known engine rejections is published, as fixed text
/// plus validated dates. Every test here fails on 31b1fa6df (free-text scrubber) and on ad8b74aae
/// (no field at all).
/// </summary>
[TestFixture]
public class EngineDiagnosticTests
{
    private const string EndRejection =
        "'wl-end' value 2020-01-01 cannot extend past the engine's allowed end date 2019-12-31.";
    private const string Published =
        "The engine rejected the end date 2020-01-01: it is past the allowed end date 2019-12-31.";

    private static Dictionary<string, string> FailLauncher() => new(StringComparer.Ordinal)
    {
        ["Studio:Backtests:LauncherKind"] = "executable",
        ["Studio:Backtests:LauncherAssembly"] = "fixtures/fail-launcher.py"
    };

    private static void WriteOutput(BacktestRoots roots, string stderr, string stdout, bool logDir = false)
    {
        var fixtures = Path.Combine(roots.Lean, "fixtures");
        Directory.CreateDirectory(fixtures);
        File.WriteAllText(Path.Combine(fixtures, "failure-stderr.txt"), stderr);
        File.WriteAllText(Path.Combine(fixtures, "failure-stdout.txt"), stdout);
        File.WriteAllText(Path.Combine(fixtures, "failure-log-dir.txt"), logDir ? "1" : "");
    }

    private static async Task<(string Id, JsonElement View)> RunFailing(
        BacktestHostFixture host, BacktestRoots roots, string stderr, string stdout, bool logDir = false)
    {
        WriteOutput(roots, stderr, stdout, logDir);
        var response = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, text);
        using var started = JsonDocument.Parse(text);
        var id = started.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 60);
        Assert.AreEqual(RunStatus.Failed, manifest.Status, manifest.FailureCode);
        Assert.AreEqual(FailureCodes.EngineError, manifest.FailureCode);
        var view = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs/" + id)).RootElement;
        return (id, view);
    }

    private static string Detail(JsonElement view)
    {
        Assert.IsTrue(view.TryGetProperty("failureDetail", out var detail),
            "the field must exist: " + view);
        return detail.ValueKind == JsonValueKind.Null ? null : detail.GetString();
    }

    [Test]
    public async Task RecognizedRejectionSurvivesTeardownNoise()
    {
        var roots = BacktestTestSupport.NewScratch("j3-recognized");
        await using var host = await BacktestHostFixture.StartAsync(roots, FailLauncher());
        // Three later stdout lines (packet cleanup, exit trace) must not push the rejection out.
        var stdout = "INFO:: PacketHandler: cleanup\nINFO:: Transport: closed\n" +
                     "INFO:: Program.Main(): Exiting Lean after 3 runs\n";
        var (_, view) = await RunFailing(host, roots, EndRejection + "\n", stdout);
        Assert.AreEqual(Published, Detail(view));
    }

    [Test]
    public async Task StrategyOriginErrorIsNotPublished()
    {
        var roots = BacktestTestSupport.NewScratch("j3-strategy-origin");
        await using var host = await BacktestHostFixture.StartAsync(roots, FailLauncher());
        var stderr = "ERROR:: Engine.Run(): System.ArgumentException: Strategy configuration accepted\n";
        var (_, view) = await RunFailing(host, roots, stderr, "");
        Assert.IsNull(Detail(view), "strategy-origin text must not be published as an engine message");
    }

    [Test]
    public async Task UnrecognizedOutputHasNoDetail()
    {
        var roots = BacktestTestSupport.NewScratch("j3-unrecognized");
        await using var host = await BacktestHostFixture.StartAsync(roots, FailLauncher());
        var stderr = "Traceback (most recent call last):\n  File \"x.py\", line 1\nValueError: nope\n";
        var (_, view) = await RunFailing(host, roots, stderr, "");
        Assert.IsNull(Detail(view));
    }

    [Test]
    public async Task NonRegularDiagnosticFileIsNonFatal()
    {
        var roots = BacktestTestSupport.NewScratch("j3-log-dir");
        await using var host = await BacktestHostFixture.StartAsync(roots, FailLauncher());
        // log.txt is a directory and stderr/stdout are empty: collection must not change the code.
        var (_, view) = await RunFailing(host, roots, "", "", logDir: true);
        Assert.IsNull(Detail(view));
    }

    [Test]
    public async Task TerminalFrameJsonEqualsListAndDetail()
    {
        var roots = BacktestTestSupport.NewScratch("j3-sse-json");
        await using var host = await BacktestHostFixture.StartAsync(roots, FailLauncher());
        var stdout = "INFO:: PacketHandler: cleanup\nINFO:: Transport: closed\n" +
                     "INFO:: Program.Main(): Exiting Lean after 3 runs\n";
        var (id, view) = await RunFailing(host, roots, EndRejection + "\n", stdout);
        var expected = Detail(view);
        Assert.AreEqual(Published, expected);

        using var list = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs"));
        var row = list.RootElement.EnumerateArray().Single(entry => entry.GetProperty("id").GetString() == id);
        Assert.AreEqual(expected, row.GetProperty("failureDetail").GetString());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var response = await host.Client.GetAsync(
            "/api/runs/" + id + "/events", HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(cts.Token);
        var terminal = body.Split("\n\n")
            .Select(frame => frame.Split('\n'))
            .Select(lines => lines.FirstOrDefault(line => line.StartsWith("data: ", StringComparison.Ordinal)))
            .Where(line => line != null)
            .Select(line => JsonDocument.Parse(line["data: ".Length..]).RootElement)
            .FirstOrDefault(eventJson => eventJson.GetProperty("phase").GetString() == RunStatus.Failed);
        Assert.AreNotEqual(JsonValueKind.Undefined, terminal.ValueKind, "no terminal frame: " + body);
        Assert.AreEqual(expected, terminal.GetProperty("failureDetail").GetString());
    }

    [Test]
    public async Task CancelRaceDoesNotPublishDetail()
    {
        var roots = BacktestTestSupport.NewScratch("j3-cancel-race");
        WriteOutput(roots, EndRejection + "\n", "");
        await using var host = await BacktestHostFixture.StartAsync(roots, FailLauncher());
        var commitWaiting = new ManualResetEventSlim();
        var releaseCommit = new ManualResetEventSlim();
        SetProperty(host, "LockedGate", (Action<string>)(name =>
        {
            if (name == "commit-wait")
            {
                commitWaiting.Set();
                releaseCommit.Wait(TimeSpan.FromSeconds(30));
            }
        }));
        var response = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
        using var started = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var id = started.RootElement.GetProperty("id").GetString()!;
        Assert.IsTrue(await Task.Run(() => commitWaiting.Wait(TimeSpan.FromSeconds(20))),
            "the commit never reached the gate");
        var cancel = await host.PostAsync($"/api/runs/{id}/cancel", new { });
        releaseCommit.Set();
        var terminal = await BacktestTestSupport.WaitForTerminal(host, id, 30);
        Assert.AreEqual(RunStatus.Cancelled, terminal.Status);
        using var view = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs/" + id));
        Assert.IsNull(Detail(view.RootElement), "a cancelled run must not publish the engine detail");
        cancel.Dispose();
    }

    [Test]
    public async Task OldManifestStillLoads()
    {
        var roots = BacktestTestSupport.NewScratch("j3-old-manifest");
        WriteOwnedManifest(roots, "old-run", ManifestJson("old-run", null));
        await using var host = await BacktestHostFixture.StartAsync(roots);
        using var view = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs/old-run"));
        Assert.IsNull(Detail(view.RootElement));
    }

    [Test]
    public async Task OversizedStoredDetailIsRejected()
    {
        var roots = BacktestTestSupport.NewScratch("j3-oversized");
        WriteOwnedManifest(roots, "big-run", ManifestJson("big-run", new string('A', 1_000_000)));
        await using var host = await BacktestHostFixture.StartAsync(roots);
        using var view = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs/big-run"));
        Assert.IsNull(Detail(view.RootElement), "an oversized stored detail must be rejected, not sliced");
    }

    [Test]
    public async Task NonAllowlistStoredDetailIsRejected()
    {
        var roots = BacktestTestSupport.NewScratch("j3-nonallowlist");
        WriteOwnedManifest(roots, "junk-run",
            ManifestJson("junk-run", "token=DEMO_VALUE user:pass@localhost:8080"));
        await using var host = await BacktestHostFixture.StartAsync(roots);
        using var view = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs/junk-run"));
        Assert.IsNull(Detail(view.RootElement), "a non-allowlist stored detail must be rejected");
    }

    [Test]
    public void PageRowHiddenWhenEmpty()
    {
        var script = File.ReadAllText(Path.Combine(
            BacktestTestSupport.RepoRoot, "WLStyle.Studio", "wwwroot", "backtest", "backtest.js"));
        StringAssert.Contains("if (manifest.failureDetail) rows['engine message']", script);
        Assert.IsFalse(script.Contains("innerHTML", StringComparison.Ordinal),
            "the engine message must be rendered with textContent only");
    }

    private static void WriteOwnedManifest(BacktestRoots roots, string folder, string json)
    {
        var run = Directory.CreateDirectory(Path.Combine(roots.Results, folder)).FullName;
        File.WriteAllText(Path.Combine(run, ".run-owned"), string.Empty);
        File.WriteAllText(Path.Combine(run, "manifest.json"), json);
    }

    private static string ManifestJson(string id, string detail) => $$"""
        {
          "schemaVersion": 2,
          "id": "{{id}}",
          "status": "failed",
          "phase": "failed",
          "strategy": "QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4ScoreCardRegressionAlgorithm",
          "dataset": "local-lean",
          "symbols": ["SPY"],
          "resolution": "Minute",
          "startDate": "2013-10-07",
          "endDate": "2013-10-07",
          "failureCode": "engine-error",
          "failureReason": "engine-error",
          "failureDetail": {{(detail == null ? "null" : JsonSerializer.Serialize(detail))}},
          "createdUtc": "2026-11-01T00:00:00+00:00",
          "updatedUtc": "2026-11-01T00:00:00+00:00"
        }
        """;

    private static void SetProperty(BacktestHostFixture host, string name, object value)
    {
        var coordinator = host.Services.GetService(typeof(RunCoordinator));
        Assert.NotNull(coordinator, "host-owned coordinator seam missing");
        var property = coordinator!.GetType().GetProperty(name);
        Assert.NotNull(property, $"seam '{name}' is missing");
        property!.SetValue(coordinator, value);
    }
}