using System.Diagnostics;
using System.Net;
using System.Text.Json;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// J3-ENGINE-DIAG: only a narrow allowlist of known engine rejections is published, as fixed text
/// plus validated dates. The security, selection, I/O and page cases fail on ad8b74aae; the two
/// compatibility guards (old manifest, non-regular leaf) assert behaviour that is the same there.
/// </summary>
[TestFixture] public class EngineDiagnosticTests { private const string EndRejection =
    "'wl-end' value 2020-01-01 cannot extend past the engine's allowed end date 2019-12-31.";
private const string Published =
    "The engine rejected the end date 2020-01-01: it is past the allowed end date 2019-12-31.";

private static Dictionary<string, string> FailLauncher() => new(StringComparer.Ordinal)
{
    ["Studio:Backtests:LauncherKind"] = "executable",
    ["Studio:Backtests:LauncherAssembly"] = "fixtures/fail-launcher.py"
};

private static string Fixtures(BacktestRoots roots) => Path.Combine(roots.Lean, "fixtures");

private static void WriteOutput(BacktestRoots roots, string stderr, string stdout,
    bool logDir = false, bool logFifo = false, bool hold = false, string log = null)
{
    var fixtures = Fixtures(roots);
    Directory.CreateDirectory(fixtures);
    File.WriteAllText(Path.Combine(fixtures, "failure-stderr.txt"), stderr);
    File.WriteAllText(Path.Combine(fixtures, "failure-stdout.txt"), stdout);
    WriteMarker(fixtures, "failure-log-dir.txt", logDir);
    WriteMarker(fixtures, "failure-log-fifo.txt", logFifo);
    WriteMarker(fixtures, "failure-hold.txt", hold);
    if (log != null)
    {
        File.WriteAllText(Path.Combine(fixtures, "failure-log.txt"), log);
    }
}

private static void WriteMarker(string fixtures, string name, bool on)
{
    var path = Path.Combine(fixtures, name);
    if (on)
    {
        File.WriteAllText(path, "1");
    }
    else if (File.Exists(path))
    {
        File.Delete(path);
    }
}

private static async Task<(string Id, JsonElement View)> RunFailing(
    BacktestHostFixture host, BacktestRoots roots, string stderr, string stdout,
    bool logDir = false, bool logFifo = false, string log = null)
{
    WriteOutput(roots, stderr, stdout, logDir, logFifo, log: log);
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
    Assert.IsTrue(view.TryGetProperty("failureDetail", out var detail), "the field must exist: " + view);
    return detail.ValueKind == JsonValueKind.Null ? null : detail.GetString();
}

private static string RawManifest(BacktestRoots roots, string id) =>
    File.ReadAllText(Path.Combine(roots.Results, id, "manifest.json"));

private static string TerminalDetail(string body)
{
    foreach (var frame in body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
    {
        var data = frame.Split('\n')
            .FirstOrDefault(line => line.StartsWith("data: ", StringComparison.Ordinal));
        if (data == null)
        {
            continue;
        }
        using var doc = JsonDocument.Parse(data["data: ".Length..]);
        if (doc.RootElement.GetProperty("phase").GetString() == RunStatus.Failed)
        {
            return doc.RootElement.GetProperty("failureDetail").GetString();
        }
    }
    Assert.Fail("no terminal frame: " + body);
    return null;
}

[Test]
public async Task RecognizedRejectionSurvivesTeardownNoise()
{
    var roots = BacktestTestSupport.NewScratch("j3-recognized");
    await using var host = await BacktestHostFixture.StartAsync(roots, FailLauncher());
    var stdout = "INFO:: PacketHandler: cleanup\nINFO:: Transport: closed\n" +
                 "INFO:: Program.Main(): Exiting Lean after 3 runs\n";
    var (_, view) = await RunFailing(host, roots, EndRejection + "\n", stdout);
    Assert.AreEqual(Published, Detail(view));
}

[Test]
public async Task TwoRecognizedSourcesPreferStderr()
{
    var roots = BacktestTestSupport.NewScratch("j3-two-sources");
    await using var host = await BacktestHostFixture.StartAsync(roots, FailLauncher());
    var other = "'wl-end' value 2021-02-02 cannot extend past the engine's allowed end date 2021-02-01.";
    var (_, view) = await RunFailing(host, roots, EndRejection + "\n", other + "\n");
    Assert.AreEqual(Published, Detail(view), "stderr must win over a later stdout rejection");
}

[Test]
public async Task PositiveLogTextFallback()
{
    var roots = BacktestTestSupport.NewScratch("j3-log-fallback");
    await using var host = await BacktestHostFixture.StartAsync(roots, FailLauncher());
    var (_, view) = await RunFailing(host, roots, "noise\n", "noise\n", log: EndRejection + "\n");
    Assert.AreEqual(Published, Detail(view));
}

[Test]
public async Task UnrecognizedArgumentExceptionOutputHasNoDetail()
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
    var (_, view) = await RunFailing(host, roots, "", "", logDir: true);
    Assert.IsNull(Detail(view));
}

[Test]
public async Task FifoDiagnosticFileDoesNotBlock()
{
    if (!OperatingSystem.IsLinux())
    {
        Assert.Inconclusive("mkfifo is only exercised on Linux");
    }
    var roots = BacktestTestSupport.NewScratch("j3-log-fifo");
    await using var host = await BacktestHostFixture.StartAsync(roots, FailLauncher());
    var (_, view) = await RunFailing(host, roots, "", "", logFifo: true);
    Assert.IsNull(Detail(view));
}

[Test]
public async Task LiveStreamAndSynthesizedReconnectCarryDetail()
{
    var roots = BacktestTestSupport.NewScratch("j3-live-reconnect");
    WriteOutput(roots, EndRejection + "\n", "", hold: true);
    await using var host = await BacktestHostFixture.StartAsync(roots, FailLauncher());
    var response = await host.PostAsync("/api/backtests", BacktestTestSupport.Settings());
    using var started = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    var id = started.RootElement.GetProperty("id").GetString()!;
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
    var live = await host.Client.GetAsync(
        "/api/runs/" + id + "/events", HttpCompletionOption.ResponseHeadersRead, cts.Token);
    File.WriteAllText(Path.Combine(Fixtures(roots), "failure-release.txt"), "1");
    var liveBody = await live.Content.ReadAsStringAsync(cts.Token);
    Assert.AreEqual(Published, TerminalDetail(liveBody), "the live terminal frame must carry the detail");

    using var request = new HttpRequestMessage(HttpMethod.Get, "/api/runs/" + id + "/events");
    using var manifest = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs/" + id));
    var lastSequence = manifest.RootElement.GetProperty("lastEventSequence").GetInt64();
    request.Headers.Add("Last-Event-ID", lastSequence.ToString(System.Globalization.CultureInfo.InvariantCulture));
    var replay = await host.Client.SendAsync(request, cts.Token);
    var replayBody = await replay.Content.ReadAsStringAsync(cts.Token);
    Assert.AreEqual(Published, TerminalDetail(replayBody), "the synthesized reconnect frame must carry the detail");
}

[Test]
public async Task CancelledManifestDoesNotCarryDetail()
{
    var roots = BacktestTestSupport.NewScratch("j3-cancelled-manifest");
    WriteOwnedManifest(roots, "cancelled-run", CancelledManifest("cancelled-run"));
    await using var host = await BacktestHostFixture.StartAsync(roots);
    using var view = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs/cancelled-run"));
    Assert.IsNull(Detail(view.RootElement));
    foreach (var item in view.RootElement.GetProperty("events").EnumerateArray())
    {
        Assert.IsFalse(item.TryGetProperty("failureDetail", out _), "null event details must be omitted");
    }
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var response = await host.Client.GetAsync(
        "/api/runs/cancelled-run/events", HttpCompletionOption.ResponseHeadersRead, cts.Token);
    var body = await response.Content.ReadAsStringAsync(cts.Token);
    Assert.IsFalse(body.Contains(Published, StringComparison.Ordinal),
        "SSE replay must not carry the detail on a cancelled frame: " + body);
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
    using var disk = JsonDocument.Parse(RawManifest(roots, id));
    Assert.AreEqual(JsonValueKind.Null, disk.RootElement.GetProperty("failureDetail").ValueKind,
        "the raw manifest must not keep the detail when cancellation wins");
    cancel.Dispose();
}

[Test]
public async Task OldManifestOmitsPropertyStillLoads()
{
    var roots = BacktestTestSupport.NewScratch("j3-old-manifest");
    WriteOwnedManifest(roots, "old-run", OldManifest("old-run"));
    await using var host = await BacktestHostFixture.StartAsync(roots);
    using var view = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs/old-run"));
    Assert.IsNull(Detail(view.RootElement));
}

[Test]
public void OversizedStoredDetailRejectedByLoad()
{
    var roots = BacktestTestSupport.NewScratch("j3-oversized-load");
    var store = new RunStore(roots.Paths, new RootedPathResolver(roots.Paths));
    WriteOwnedManifest(roots, "big-run", ManifestJson("big-run", new string('A', 1_000_000)));
    var loaded = store.Load("big-run");
    Assert.IsNull(loaded.FailureDetail, "RunStore.Load must reject an oversized stored detail");
}

[Test]
public void NonAllowlistStoredDetailRejectedByLoad()
{
    var roots = BacktestTestSupport.NewScratch("j3-nonallowlist-load");
    var store = new RunStore(roots.Paths, new RootedPathResolver(roots.Paths));
    WriteOwnedManifest(roots, "junk-run",
        ManifestJson("junk-run", "token=DEMO_VALUE user:pass@localhost:8080"));
    var loaded = store.Load("junk-run");
    Assert.IsNull(loaded.FailureDetail, "RunStore.Load must reject a non-allowlist stored detail");
}

[Test]
public void StoredDetailWithTrailingLfIsRejected()
{
    var roots = BacktestTestSupport.NewScratch("j3-trailing-lf");
    var store = new RunStore(roots.Paths, new RootedPathResolver(roots.Paths));
    WriteOwnedManifest(roots, "lf-run", ManifestJson("lf-run", Published + "\n"));
    var loaded = store.Load("lf-run");
    Assert.IsNull(loaded.FailureDetail, "a trailing LF is not the exact stored shape");
}

[Test]
public async Task HostileChildOutputIsNotPublished()
{
    var roots = BacktestTestSupport.NewScratch("j3-hostile-child");
    await using var host = await BacktestHostFixture.StartAsync(roots, FailLauncher());
    var stderr = "\x1b[31mERROR\x1b[0m /home/marker-user/lean/Algorithm.cs:42 " +
                 "token=SECRET123 user:pass@localhost:8080\n";
    var (id, view) = await RunFailing(host, roots, stderr, "");
    Assert.IsNull(Detail(view));
    var raw = RawManifest(roots, id);
    foreach (var marker in new[] { "/home/", "marker-user", "SECRET123", "localhost:8080", "\x1b" })
    {
        Assert.IsFalse(raw.Contains(marker, StringComparison.Ordinal),
            $"the raw manifest leaked '{marker}'");
    }
}

[Test]
public async Task MegaByteChildOutputIsBounded()
{
    var roots = BacktestTestSupport.NewScratch("j3-megabyte-child");
    await using var host = await BacktestHostFixture.StartAsync(roots, FailLauncher());
    var (id, view) = await RunFailing(host, roots, new string('x', 1_000_000) + "\n", "");
    Assert.IsNull(Detail(view));
    var raw = RawManifest(roots, id);
    Assert.IsTrue(raw.Length < 8192, "the raw manifest must stay bounded: " + raw.Length);
}

[Test]
public async Task SilentChildHasNoDetail()
{
    var roots = BacktestTestSupport.NewScratch("j3-silent-child");
    await using var host = await BacktestHostFixture.StartAsync(roots, FailLauncher());
    var (id, view) = await RunFailing(host, roots, "", "");
    Assert.IsNull(Detail(view));
    using var disk = JsonDocument.Parse(RawManifest(roots, id));
    Assert.AreEqual(JsonValueKind.Null, disk.RootElement.GetProperty("failureDetail").ValueKind);
}

[Test]
public void PageShowsEngineMessageImmediatelyAfterFailureCode()
{
    var scriptPath = Path.Combine(
        BacktestTestSupport.RepoRoot, "WLStyle.Studio", "wwwroot", "backtest", "backtest.js");
    var script = File.ReadAllText(scriptPath);
    Assert.IsFalse(script.Contains("innerHTML", StringComparison.Ordinal),
        "the engine message must be rendered with textContent only");
    var node = Environment.GetEnvironmentVariable("NODE_BIN") ?? "node";
    var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "tmp", "lean-p5", "j3-page-" + Guid.NewGuid().ToString("N"));
    try
    {
        Directory.CreateDirectory(dir);
        var harness = Path.Combine(dir, "harness.js");
        File.WriteAllText(harness, PageHarness);
        var psi = new ProcessStartInfo(node, $"\"{harness}\" \"{scriptPath}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        Process proc;
        try
        {
            proc = Process.Start(psi) ?? throw new System.ComponentModel.Win32Exception("Node did not start.");
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            Assert.Inconclusive($"Node is required for the page harness: {exception.Message}");
            return;
        }
        using (proc)
        {
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(30_000))
            {
                proc.Kill(entireProcessTree: true);
                Assert.Fail("The page harness did not exit within 30 seconds.");
            }
            var stdout = stdoutTask.GetAwaiter().GetResult();
            var stderr = stderrTask.GetAwaiter().GetResult();
            Assert.AreEqual(0, proc.ExitCode, stderr + stdout);
            Assert.AreEqual("present=engine message:boom,null=build digest:omitted,omitted=build digest:omitted", stdout.Trim());
        }
    }
    finally
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }
}

private const string PageHarness = """
    const fs = require('fs');
    const elements = new Map();
    function makeEl(id) {
      return { id, textContent: '', value: '', disabled: false, children: [], dataset: {},
        classList: { add() {}, remove() {} }, addEventListener() {},
        append(...n) { this.children.push(...n); }, replaceChildren() { this.children = []; },
        querySelectorAll() { return []; } };
    }
    function el(id) { if (!elements.has(id)) elements.set(id, makeEl(id)); return elements.get(id); }
    global.document = { getElementById: el, createElement: (tag) => makeEl(tag),
      querySelectorAll: () => [], cookie: '' };
    global.fetch = async () => ({ ok: true, text: async () => '[]' });
    global.AbortController = class { constructor() { this.signal = {}; } abort() {} };
    global.EventSource = class { addEventListener() {} close() {} };
    eval(fs.readFileSync(process.argv[2], 'utf8'));
    const out = [];
    for (const [name, detail] of [['present', 'boom'], ['null', null], ['omitted', undefined]]) {
      const manifest = { id: 'r', status: 'failed', phase: 'failed', failureCode: 'engine-error', buildDigest: 'digest' };
      if (name !== 'omitted') manifest.failureDetail = detail;
      renderManifest(manifest);
      const rows = el('run-summary').children;
      const failureIndex = rows.findIndex((row, index) => index % 2 === 0 && row.textContent === 'failure code');
      const nextKey = rows[failureIndex + 2]?.textContent || 'missing';
      const messageIndex = rows.findIndex((row, index) => index % 2 === 0 && row.textContent === 'engine message');
      const message = messageIndex < 0 ? 'omitted' : rows[messageIndex + 1].textContent;
      out.push(name + '=' + nextKey + ':' + message);
    }
    console.log(out.join(','));
    """;

private static void WriteOwnedManifest(BacktestRoots roots, string folder, string json)
{
    var run = Directory.CreateDirectory(Path.Combine(roots.Results, folder)).FullName;
    File.WriteAllText(Path.Combine(run, ".run-owned"), string.Empty);
    File.WriteAllText(Path.Combine(run, "manifest.json"), json);
}

private static string OldManifest(string id) => $$"""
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

private static string CancelledManifest(string id) => $$"""
    {
      "schemaVersion": 2,
      "id": "{{id}}",
      "status": "cancelled",
      "phase": "cancelled",
      "strategy": "QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4ScoreCardRegressionAlgorithm",
      "dataset": "local-lean",
      "symbols": ["SPY"],
      "resolution": "Minute",
      "startDate": "2013-10-07",
      "endDate": "2013-10-07",
      "failureCode": "cancelled",
      "failureReason": "cancelled",
      "failureDetail": {{JsonSerializer.Serialize(Published)}},
      "lastEventSequence": 1,
      "events": [ { "sequence": 1, "atUtc": "2026-11-01T00:00:00+00:00", "phase": "cancelled", "level": "info",
                    "code": "run-cancelled", "counters": {} } ],
      "createdUtc": "2026-11-01T00:00:00+00:00",
      "updatedUtc": "2026-11-01T00:00:00+00:00"
    }
    """;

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
      "failureDetail": {{JsonSerializer.Serialize(detail)}},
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

    [Test]
    public void PersistenceFaultOverlayHidesStoredDiagnostic()
    {
        var manifest = new RunManifest
        {
            SchemaVersion = RunStore.CurrentSchema,
            Id = "run",
            Status = RunStatus.Failed,
            Phase = RunStatus.Failed,
            FailureCode = FailureCodes.EngineError,
            FailureDetail = Published,
            Events = new List<RunEvent>
            {
                new(1, DateTimeOffset.UtcNow, RunStatus.Failed, "error", "run-engine-error", new Dictionary<string, long>())
            }
        };
        var view = RunView.From(manifest, "run",
            new ProjectionContext(new Dictionary<string, StrategyDescriptor>(), string.Empty), persistenceFault: true);
        Assert.AreEqual(RunStatus.PersistenceFault, view.Status);
        Assert.IsNull(view.FailureDetail);
        Assert.AreEqual(0, view.Events.Count);
    }

    [Test]
    public async Task RejectedStderrSymlinkDoesNotHideStdoutDiagnostic()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Replacing an open stderr log is only exercised on Linux");
        }
        var roots = BacktestTestSupport.NewScratch("j3-stderr-symlink");
        { var fixtures = Fixtures(roots); Directory.CreateDirectory(fixtures); WriteMarker(fixtures, "failure-stderr-symlink.txt", true); }
        await using var host = await BacktestHostFixture.StartAsync(roots, FailLauncher());
        var competing = "'wl-end' value 2021-02-02 cannot extend past the engine's allowed end date 2021-02-01.";
        var (_, view) = await RunFailing(host, roots, EndRejection + "\n", EndRejection + "\n", log: competing + "\n");
        Assert.AreEqual(Published, Detail(view), "a refused stderr leaf must not hide stdout");
    }
}
