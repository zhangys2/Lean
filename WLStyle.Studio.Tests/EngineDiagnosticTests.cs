using System.Net;
using System.Text.Json;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// J3-ENGINE-DIAG: a failed child's own message is surfaced as a bounded, scrubbed
/// <c>failureDetail</c>. Every test here fails on ad8b74aae, where the field does not exist.
/// </summary>
[TestFixture]
public class EngineDiagnosticTests
{
    private const int MaxChars = 400;

    private static Dictionary<string, string> FailLauncher() => new(StringComparer.Ordinal)
    {
        ["Studio:Backtests:LauncherKind"] = "executable",
        ["Studio:Backtests:LauncherAssembly"] = "fixtures/fail-launcher.py"
    };

    private static void WriteOutput(BacktestRoots roots, string stderr, string stdout)
    {
        var fixtures = Path.Combine(roots.Lean, "fixtures");
        Directory.CreateDirectory(fixtures);
        File.WriteAllText(Path.Combine(fixtures, "failure-stderr.txt"), stderr);
        File.WriteAllText(Path.Combine(fixtures, "failure-stdout.txt"), stdout);
    }

    private static async Task<(string Id, JsonElement View)> RunFailing(
        BacktestHostFixture host, BacktestRoots roots, string stderr, string stdout)
    {
        WriteOutput(roots, stderr, stdout);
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

    [Test]
    public async Task EngineFailureSurfacesBoundedDetail()
    {
        var roots = BacktestTestSupport.NewScratch("j3-diag-plain");
        await using var host = await BacktestHostFixture.StartAsync(roots, FailLauncher());
        var (id, view) = await RunFailing(host, roots,
            "ValueError: bad parameter 'cash'\n", "");
        Assert.IsTrue(view.TryGetProperty("failureDetail", out var detail),
            "the engine message must be surfaced: " + view);
        Assert.AreEqual(JsonValueKind.String, detail.ValueKind);
        var text = detail.GetString()!;
        StringAssert.Contains("ValueError: bad parameter", text);
        Assert.IsTrue(text.Length <= MaxChars, "detail must be capped: " + text.Length);
        Assert.IsTrue(text.Split('\n').Length <= 3, "detail must be at most 3 lines: " + text);

        // List and detail agree.
        using var list = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs"));
        var row = list.RootElement.EnumerateArray().Single(entry => entry.GetProperty("id").GetString() == id);
        Assert.AreEqual(text, row.GetProperty("failureDetail").GetString());
    }

    [Test]
    public async Task EngineFailureScrubsPathsTokensAnsiAndCaps()
    {
        var roots = BacktestTestSupport.NewScratch("j3-diag-scrub");
        await using var host = await BacktestHostFixture.StartAsync(roots, FailLauncher());
        var stderr = "\x1b[31mERROR\x1b[0m /home/marker-user/lean/Algorithm.cs:42 " +
                     "token=SECRET123 mail=marker@example.com\n" + new string('x', 5000) + "\n";
        var (_, view) = await RunFailing(host, roots, stderr, "");
        var text = view.GetProperty("failureDetail").GetString()!;
        Assert.IsFalse(text.Contains("\x1b", StringComparison.Ordinal), "ANSI must be stripped");
        Assert.IsFalse(text.Contains("/home/", StringComparison.Ordinal), "absolute path must be replaced");
        Assert.IsFalse(text.Contains("marker-user", StringComparison.Ordinal), "home directory must be replaced");
        Assert.IsFalse(text.Contains("SECRET123", StringComparison.Ordinal), "token must be redacted");
        Assert.IsFalse(text.Contains("marker@example.com", StringComparison.Ordinal), "email must be redacted");
        StringAssert.Contains("<path>", text);
        Assert.IsTrue(text.Length <= MaxChars, "detail must be capped: " + text.Length);
        Assert.IsTrue(text.Split('\n').Length <= 3, "detail must be at most 3 lines");
    }

    [Test]
    public async Task EngineFailureWithoutOutputHasNoDetail()
    {
        var roots = BacktestTestSupport.NewScratch("j3-diag-empty");
        await using var host = await BacktestHostFixture.StartAsync(roots, FailLauncher());
        var (_, view) = await RunFailing(host, roots, "", "");
        Assert.IsTrue(view.TryGetProperty("failureDetail", out var detail),
            "the field must exist even when the child said nothing: " + view);
        Assert.AreEqual(JsonValueKind.Null, detail.ValueKind, "no output means no detail");
    }

    [Test]
    public async Task TerminalFrameCarriesFailureDetail()
    {
        var roots = BacktestTestSupport.NewScratch("j3-diag-sse");
        await using var host = await BacktestHostFixture.StartAsync(roots, FailLauncher());
        var (id, view) = await RunFailing(host, roots, "boom: engine rejected the window\n", "");
        var text = view.GetProperty("failureDetail").GetString()!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var response = await host.Client.GetAsync(
            "/api/runs/" + id + "/events", HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(cts.Token);
        StringAssert.Contains("failureDetail", body);
        StringAssert.Contains(text, body);
    }

    [Test]
    public async Task LegacyManifestWithoutFailureDetailStillLoads()
    {
        var roots = BacktestTestSupport.NewScratch("j3-diag-legacy");
        WriteOwnedManifest(roots, "legacy-run", LegacyManifest("legacy-run"));
        await using var host = await BacktestHostFixture.StartAsync(roots);
        using var view = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs/legacy-run"));
        Assert.AreEqual(JsonValueKind.Null, view.RootElement.GetProperty("failureDetail").ValueKind);
    }

    [Test]
    public async Task HostileFailureDetailIsCappedOnRead()
    {
        var roots = BacktestTestSupport.NewScratch("j3-diag-hostile");
        WriteOwnedManifest(roots, "hostile-run",
            ManifestWithDetail("hostile-run", new string('A', 1_000_000)));
        await using var host = await BacktestHostFixture.StartAsync(roots);
        using var view = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs/hostile-run"));
        var text = view.RootElement.GetProperty("failureDetail").GetString()!;
        Assert.IsTrue(text.Length <= MaxChars, "a hostile manifest must be capped on read: " + text.Length);
    }

    [Test]
    public void PageRendersFailureDetailWithoutInnerHTML()
    {
        var script = File.ReadAllText(Path.Combine(
            BacktestTestSupport.RepoRoot, "WLStyle.Studio", "wwwroot", "backtest", "backtest.js"));
        Assert.IsFalse(script.Contains("innerHTML", StringComparison.Ordinal),
            "the engine message must be rendered with textContent only");
        StringAssert.Contains("failureDetail", script);
    }

    private static void WriteOwnedManifest(BacktestRoots roots, string folder, string json)
    {
        var run = Directory.CreateDirectory(Path.Combine(roots.Results, folder)).FullName;
        File.WriteAllText(Path.Combine(run, ".run-owned"), string.Empty);
        File.WriteAllText(Path.Combine(run, "manifest.json"), json);
    }

    private static string LegacyManifest(string id) => $$"""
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
          "createdUtc": "2026-11-01T00:00:00+00:00",
          "updatedUtc": "2026-11-01T00:00:00+00:00"
        }
        """;

    private static string ManifestWithDetail(string id, string detail) => $$"""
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
          "failureDetail": {{JsonSerializer.Serialize(detail)}},
          "createdUtc": "2026-11-01T00:00:00+00:00",
          "updatedUtc": "2026-11-01T00:00:00+00:00"
        }
        """;}
