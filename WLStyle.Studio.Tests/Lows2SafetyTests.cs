using System.Net;
using System.Reflection;
using System.Text.Json;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.Security;
using static QuantConnect.WLStyle.Studio.Tests.HistoryTestSupport;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// LOWS-2: engine digest stamp cache, unavailable projection row, Equity samples naming.
/// Reflection keeps this file compiling against origin/master for the fail-on-base proof.
/// </summary>
[TestFixture]
public class Lows2SafetyTests
{
    [Test]
    public void EngineDigestListUsesStampCacheAndLaunchForceRefreshRehashes()
    {
        var roots = BacktestTestSupport.NewScratch("lows2-engine-cache");
        var options = new BacktestRunOptions
        {
            LauncherConfig = "fixtures/base-config.json",
            AlgorithmAssembly = "fixtures/QuantConnect.Algorithm.CSharp.dll",
            LauncherAssembly = "fixtures/hang-launcher.py"
        };
        var catalog = new StrategyCatalog(roots.Paths, new RootedPathResolver(roots.Paths), options);
        Assert.Greater(catalog.List().Count, 0);

        var readsProp = typeof(StrategyCatalog).GetProperty("EngineDigestReads",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.IsNotNull(readsProp, "EngineDigestReads seam missing on this build");
        var readContract = typeof(StrategyCatalog).GetMethod("ReadContract",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null, types: new[] { typeof(bool) }, modifiers: null);
        Assert.IsNotNull(readContract, "ReadContract(forceRefresh) overload missing on this build");

        var afterFirst = (int)readsProp.GetValue(catalog)!;
        Assert.Greater(afterFirst, 0, "first List must hash the engine DLL");
        catalog.List();
        Assert.AreEqual(afterFirst, (int)readsProp.GetValue(catalog)!,
            "a second List with unchanged length+mtime must not re-hash");
        readContract.Invoke(catalog, new object[] { true });
        Assert.AreEqual(afterFirst + 1, (int)readsProp.GetValue(catalog)!,
            "launch-style forceRefresh must re-hash even on a stamp hit");
    }

    [Test]
    public async Task SameStampEngineRewriteAtLaunchStillFailsBuildChanged()
    {
        // Rule: List caches by length+mtime; the launch gate always force-refreshes the digest, so
        // a same-stamp content rewrite is still build-changed.
        var roots = BacktestTestSupport.NewScratch("lows2-same-stamp");
        await using var host = await BacktestHostFixture.StartAsync(roots);
        var coordinator = host.Services.GetService(typeof(RunCoordinator));
        Assert.NotNull(coordinator);
        var gateProp = coordinator!.GetType().GetProperty("Gate");
        Assert.NotNull(gateProp);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<string, Task> gate = async name =>
        {
            if (string.Equals(name, "launch", StringComparison.Ordinal))
            {
                entered.TrySetResult();
                var engine = Path.Combine(roots.Lean, "fixtures", "QuantConnect.Algorithm.WLStyle.dll");
                var info = new FileInfo(engine);
                var mtime = info.LastWriteTimeUtc;
                var length = info.Length;
                var bytes = File.ReadAllBytes(engine);
                bytes[Math.Min(16, bytes.Length - 1)] ^= 0x5A;
                File.WriteAllBytes(engine, bytes);
                File.SetLastWriteTimeUtc(engine, mtime);
                Assert.AreEqual(length, new FileInfo(engine).Length, "length must stay identical");
                await release.Task.ConfigureAwait(false);
            }
        };
        gateProp!.SetValue(coordinator, gate);
        var id = await Start(host, BacktestTestSupport.Settings());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
        release.TrySetResult();
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 30);
        Assert.AreEqual(RunStatus.Failed, manifest.Status, manifest.FailureCode);
        Assert.AreEqual("build-changed", manifest.FailureCode);
    }

    [Test]
    public async Task ThrowingManifestProjectionShowsUnavailableRow()
    {
        var probe = typeof(RunView).GetProperty("ProjectionProbe",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.IsNotNull(probe, "ProjectionProbe seam missing on this build");

        var roots = BacktestTestSupport.NewScratch("lows2-proj-fail");
        WriteOwned(roots, "boom", ForgedCompleted("boom"));
        await using var host = await BacktestHostFixture.StartAsync(roots);
        Action<RunManifest> thrower = manifest =>
        {
            if (string.Equals(manifest.Id, "boom", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("forced projection failure");
            }
        };
        probe.SetValue(null, thrower);
        try
        {
            var response = await host.Client.GetAsync("/api/runs");
            var text = await response.Content.ReadAsStringAsync();
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, text);
            using var doc = JsonDocument.Parse(text);
            var boom = doc.RootElement.EnumerateArray()
                .SingleOrDefault(entry => entry.GetProperty("id").GetString() == "boom");
            Assert.AreNotEqual(default(JsonElement), boom, "throwing projection must not drop the run");
            Assert.AreEqual(RunStatus.Failed, boom.GetProperty("status").GetString(),
                "a stored projection failure in the list must be terminal failed like detail");
            Assert.AreEqual("projection-failed", boom.GetProperty("failureCode").GetString());
            Assert.AreEqual("projection-failed", boom.GetProperty("failureReason").GetString());
        }
        finally
        {
            probe.SetValue(null, null);
        }
    }

    [Test]
    public async Task CoverageEquitySectionIsNamedEquitySamples()
    {
        await using var host = await Host.StartAsync();
        var curve = new[]
        {
            new HistoryCurveSpec("2013-10-07T10:00:00Z", 100000m, 0m, 0m),
            new HistoryCurveSpec("2013-10-07T11:00:00Z", 100100m, -5m, -0.005m)
        };
        Stage(host.Scratch, new HistoryRunSpec("eq-a", Curve: curve));
        Stage(host.Scratch, new HistoryRunSpec("eq-b", Curve: curve));
        var data = Parse(await host.Client.GetStringAsync("/api/history/compare?a=eq-a&b=eq-b"));
        Assert.IsTrue(data.Get("coverage").Get("runs").EnumerateArray()
            .Any(entry => entry.GetProperty("section").GetString() == "equityAndDrawdownCurve"));
        Assert.IsFalse(data.Get("coverage").Get("runs").EnumerateArray()
            .Any(entry => entry.GetProperty("section").GetString() == "Equity samples"));
    }

    private static async Task<string> Start(BacktestHostFixture host, object body)
    {
        var response = await host.PostAsync("/api/backtests", body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, text);
        using var started = JsonDocument.Parse(text);
        return started.RootElement.GetProperty("id").GetString()!;
    }

    private static void WriteOwned(BacktestRoots roots, string folder, string json)
    {
        var dir = Path.Combine(roots.Results, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ".run-owned"), "");
        File.WriteAllText(Path.Combine(dir, "manifest.json"), json);
    }

    private static string ForgedCompleted(string id) => $$"""
        {
          "schemaVersion": 2,
          "id": "{{id}}",
          "status": "completed",
          "phase": "completed",
          "strategy": "QuantConnect.Algorithm.CSharp.WLStyle.StudioSmaCrossWLStyle",
          "dataset": "local-lean",
          "symbols": ["SPY"],
          "resolution": "Minute",
          "startDate": "2013-10-07",
          "endDate": "2013-10-11",
          "sizer": "Quantity",
          "parameters": {},
          "passedParameters": {},
          "passedProvenance": "",
          "requested": { "symbols": ["SPY"], "resolution": "Minute", "start": "2013-10-07", "end": "2013-10-11",
                         "cash": "100000", "margin": "1", "sizer": "Quantity", "sizerAmount": "",
                         "commission": "0", "slippage": "0", "parameters": {} },
          "effective": { "symbols": "unknown", "resolution": "unknown", "start": "unknown", "end": "unknown",
                         "cash": "unknown", "margin": "unknown", "sizer": "unknown", "commission": "unknown",
                         "slippage": "unknown", "source": "result", "tradedSymbols": "unknown",
                         "tradedSymbolsSource": "unknown" },
          "buildAssembly": "build/QuantConnect.Algorithm.CSharp.dll",
          "launchedAssembly": "build/QuantConnect.Algorithm.CSharp.dll",
          "configPath": "config/lean.json",
          "failureReason": "none",
          "lastEventSequence": 1,
          "createdUtc": "2026-11-01T00:00:00+00:00",
          "updatedUtc": "2026-11-01T00:00:00+00:00",
          "completedUtc": "2026-11-01T00:01:00+00:00",
          "events": [ { "sequence": 1, "atUtc": "2026-11-01T00:01:00+00:00", "phase": "completed", "level": "info",
                        "code": "run-completed", "counters": {} } ]
        }
        """;
    [Test]
    public async Task ThrowingManifestDetailSseAndCancelShowUnavailable()
    {
        var probe = typeof(RunView).GetProperty("ProjectionProbe",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.IsNotNull(probe, "ProjectionProbe seam missing on this build");

        var roots = BacktestTestSupport.NewScratch("lows2-proj-detail");
        WriteOwned(roots, "boom", ForgedCompleted("boom"));
        await using var host = await BacktestHostFixture.StartAsync(roots);
        Action<RunManifest> thrower = manifest =>
        {
            if (string.Equals(manifest.Id, "boom", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("forced projection failure");
            }
        };
        probe.SetValue(null, thrower);
        try
        {
            // Detail: GET /api/runs/{id} must be 200 with the fixed unavailable row.
            var detailResponse = await host.Client.GetAsync("/api/runs/boom");
            var detailText = await detailResponse.Content.ReadAsStringAsync();
            Assert.AreEqual(HttpStatusCode.OK, detailResponse.StatusCode, detailText);
            using (var doc = JsonDocument.Parse(detailText))
            {
                Assert.AreEqual(RunStatus.Failed, doc.RootElement.GetProperty("status").GetString());
                Assert.AreEqual("projection-failed", doc.RootElement.GetProperty("failureCode").GetString());
            }

            // SSE opener: the stream must open (200) and end with one terminal frame (the request
            // completes), not 500 and not an endless non-terminal stream.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var sseResponse = await host.Client.GetAsync(
                "/api/runs/boom/events", HttpCompletionOption.ResponseHeadersRead, cts.Token);
            Assert.AreEqual(HttpStatusCode.OK, sseResponse.StatusCode);
            var sseBody = await sseResponse.Content.ReadAsStringAsync(cts.Token);
            StringAssert.Contains("terminal", sseBody);

            // Non-active cancel: a stored throwing run must be 409, not 500.
            var cancel = await host.PostAsync("/api/runs/boom/cancel", new { });
            Assert.AreEqual(HttpStatusCode.Conflict, cancel.StatusCode,
                await cancel.Content.ReadAsStringAsync());
        }
        finally
        {
            probe.SetValue(null, null);
        }
    }

}
