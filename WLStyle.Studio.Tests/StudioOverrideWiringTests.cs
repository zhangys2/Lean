using System.Net;
using System.Reflection;
using System.Net.Http.Json;
using System.Text.Json;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Api;
using QuantConnect.WLStyle.Studio.Backtests;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// P5-G runner wiring v2. Every test is new and fails behaviourally on origin/master: on that tree
/// the opt-in strategy is not runnable, no sizer amount exists, and no passed-parameter projection
/// is served. Assertions use HTTP/JSON and the filesystem only, so the same source compiles on master.
/// </summary>
[TestFixture]
public class StudioOverrideWiringTests
{
    private const string StudioStrategy = "QuantConnect.Algorithm.CSharp.WLStyle.StudioSmaCrossWLStyle";
    private const string FixedStrategy = "QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4ScoreCardRegressionAlgorithm";
    private const string ParityStrategy = "QuantConnect.Algorithm.CSharp.WLStyle.WLParityDemo";

    private static async Task<JsonElement> GetJson(BacktestHostFixture host, string path)
    {
        using var document = JsonDocument.Parse(await host.Client.GetStringAsync(path));
        return document.RootElement.Clone();
    }

    private static async Task<string> Start(BacktestHostFixture host, object body)
    {
        var response = await host.PostAsync("/api/backtests", body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, text);
        using var started = JsonDocument.Parse(text);
        var id = started.RootElement.GetProperty("id").GetString() ?? string.Empty;
        Assert.IsNotEmpty(id);
        return id;
    }

    private static async Task<JsonElement> Rejected(BacktestHostFixture host, object body)
    {
        var response = await host.PostAsync("/api/backtests", body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, text);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static bool HasField(JsonElement errors, string field, string messagePart)
    {
        foreach (var error in errors.EnumerateArray())
        {
            if (error.GetProperty("field").GetString() == field
                && (messagePart == null || (error.GetProperty("message").GetString() ?? string.Empty)
                    .Contains(messagePart, StringComparison.Ordinal)))
            {
                return true;
            }
        }
        return false;
    }

    [Test]
    public void CatalogDeclaresTheSizerCapabilityOnlyForTheOptInStrategy()
    {
        var roots = BacktestTestSupport.NewScratch("wiring2-catalog");
        var catalog = new StrategyCatalog(roots.Paths, new RootedPathResolver(roots.Paths),
            BacktestTestSupport.FixtureOptions());
        var studio = catalog.Find(StudioStrategy);
        Assert.NotNull(studio);
        Assert.IsTrue(studio!.Runnable, studio.RunnableReason ?? "not runnable");
        var declared = studio.Capabilities.Where(item => item.Applicable).Select(item => item.Key)
            .ToHashSet(StringComparer.Ordinal);
        CollectionAssert.Contains(declared, "wl-symbols");
        CollectionAssert.Contains(declared, "wl-sizer");
        CollectionAssert.Contains(declared, "wl-sizer-amount");
        // Base keys are applicable for every verified WLStrategyBase strategy (form v3).
        CollectionAssert.Contains(declared, "wl-start");
        CollectionAssert.Contains(declared, "wl-cash");
        CollectionAssert.Contains(declared, "wl-margin-factor");

        var fixedDescriptor = catalog.Find(FixedStrategy);
        Assert.NotNull(fixedDescriptor);
        var fixedDeclared = fixedDescriptor!.Capabilities.Where(item => item.Applicable).Select(item => item.Key)
            .ToHashSet(StringComparer.Ordinal);
        CollectionAssert.Contains(fixedDeclared, "wl-start");
        CollectionAssert.DoesNotContain(fixedDeclared, "wl-sizer");
        CollectionAssert.DoesNotContain(fixedDeclared, "wl-sizer-amount");
    }

    [Test]
    public async Task NoSizerAmountSendsNoSizerPair()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("wiring2-nosizer"));
        var id = await Start(host, new
        {
            strategy = StudioStrategy, dataset = "local-lean", symbols = new[] { "SPY" },
            resolution = "Minute", startDate = "2013-10-07", endDate = "2013-10-11",
            startingCapital = 100000m, marginFactor = 1m, sizer = "Quantity",
            commissionPerShare = 0m, slippagePercent = 0m,
            parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        });
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 60);
        Assert.AreEqual(RunStatus.Completed, manifest.Status, manifest.FailureCode);
        using var config = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(host.Roots.Results, id, "config", "lean.json")));
        var parameters = config.RootElement.GetProperty("parameters");
        Assert.IsFalse(parameters.TryGetProperty("wl-sizer", out _), "no sizer key may be sent without an amount");
        Assert.IsFalse(parameters.TryGetProperty("wl-sizer-amount", out _));
    }

    [Test]
    public async Task ExplicitSizerAmountOnAnUndeclaredStrategyIsRejected()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("wiring2-undeclared"));
        var errors = await Rejected(host, new
        {
            strategy = FixedStrategy, dataset = "local-lean", symbols = new[] { "SPY" },
            resolution = "Minute", startDate = "2013-10-07", endDate = "2013-10-07",
            startingCapital = 100000m, marginFactor = 1m, sizer = "Quantity", sizerAmount = 2m,
            commissionPerShare = 0m, slippagePercent = 0m,
            parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        });
        Assert.IsTrue(HasField(errors.GetProperty("errors"), "sizerAmount", "does not declare"),
            "an explicit amount on an undeclared capability must be rejected");
    }

    [Test]
    public async Task StrictEffectiveRangeIsRejectedWhenDatesAreOverridden()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("wiring2-dates"));
        var errors = await Rejected(host, new
        {
            strategy = StudioStrategy, dataset = "local-lean", symbols = new[] { "SPY" },
            resolution = "Minute", startDate = "2013-10-08", endDate = "2013-10-08",
            startingCapital = 100000m, marginFactor = 1m, sizer = "Quantity",
            commissionPerShare = 0m, slippagePercent = 0m,
            parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        });
        Assert.IsTrue(HasField(errors.GetProperty("errors"), "dateRange", "strictly increasing"),
            "start == end must be rejected before a run is allocated");
    }

    [Test]
    public async Task StandaloneMarginConflictIsRejected()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("wiring2-margin"));
        var errors = await Rejected(host, new
        {
            strategy = ParityStrategy, dataset = "local-lean", symbols = new[] { "SPY" },
            resolution = "Daily", startDate = "2013-10-07", endDate = "2013-10-10",
            startingCapital = 100000m, marginFactor = 2m, sizer = "Quantity",
            commissionPerShare = 0m, slippagePercent = 0m,
            parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        });
        Assert.IsTrue(HasField(errors.GetProperty("errors"), "marginFactor", "standalone"),
            "a margin that conflicts with the standalone admission factor must be rejected");
    }

    [Test]
    public async Task PassedParametersAreProjectedTypedAndOnlyAfterTheConfigExists()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("wiring2-passed"));
        var settings = BacktestTestSupport.Settings();
        settings.StartingCapital = 123456m;
        var id = await Start(host, settings);
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 60);
        Assert.AreEqual(RunStatus.Completed, manifest.Status, manifest.FailureCode);
        var view = await GetJson(host, "/api/runs/" + id);
        Assert.IsTrue(view.TryGetProperty("passedParameters", out var passed), "passedParameters missing");
        Assert.AreEqual("123456", passed.GetProperty("wl-cash").GetString(),
            "the recorded wl-cash must be the typed override actually written");
        Assert.IsFalse(passed.TryGetProperty("wl-margin-factor", out _),
            "unchanged catalog margin must not appear as a user override in passedParameters");
        Assert.IsTrue(view.TryGetProperty("passedProvenance", out var provenance));
        Assert.AreNotEqual("unavailable", provenance.GetString(),
            "a completed run with a durable config must carry a confirmed provenance");
        StringAssert.Contains("config/lean.json", provenance.GetString());
    }

    [Test]
    public async Task ForgedPassedParametersAreHiddenAndValidOnesAreProjected()
    {
        var roots = BacktestTestSupport.NewScratch("wiring2-forged");
        WriteOwnedManifest(roots, "forged-run", ForgedManifest("forged-run"));
        await using var host = await BacktestHostFixture.StartAsync(roots);
        var list = await host.Client.GetStringAsync("/api/runs");
        var detail = await host.Client.GetStringAsync("/api/runs/forged-run");
        foreach (var body in new[] { list, detail })
        {
            Assert.IsFalse(body.Contains("marker.example.internal", StringComparison.Ordinal),
                $"forged stored text was relayed: {body}");
            Assert.IsFalse(body.Contains("MARKERHOST", StringComparison.Ordinal));
        }
        using var view = JsonDocument.Parse(detail);
        var passed = view.RootElement.GetProperty("passedParameters");
        Assert.AreEqual("123.45", passed.GetProperty("wl-cash").GetString(),
            "a valid typed value must still be projected");
        Assert.IsFalse(passed.TryGetProperty("wl-commission", out _),
            "a same-grammar non-numeric value must be hidden");
    }

    private static string ForgedManifest(string id) => $$"""
        {
          "schemaVersion": 2,
          "id": "{{id}}",
          "status": "completed",
          "phase": "completed",
          "strategy": "marker.example.internal",
          "dataset": "local-lean",
          "symbols": ["MARKERHOST"],
          "resolution": "Minute",
          "startDate": "2013-10-07",
          "endDate": "2013-10-07",
          "sizer": "Quantity",
          "parameters": {},
          "passedParameters": { "wl-cash": "123.45", "wl-commission": "marker.example.internal" },
          "passedProvenance": "validated request; written to config/lean.json parameters after the config is durable",
          "requested": { "symbols": ["MARKERHOST"], "resolution": "Minute", "start": "2013-10-07", "end": "2013-10-07",
                         "cash": "100000", "margin": "1", "sizer": "Quantity", "sizerAmount": "",
                         "commission": "0", "slippage": "0", "parameters": {} },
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
          "events": [ { "sequence": 1, "atUtc": "2026-11-01T00:01:00+00:00", "phase": "completed", "level": "info",
                        "code": "run-completed", "counters": {} } ]
        }
        """;

    private static void WriteOwnedManifest(BacktestRoots roots, string folder, string json)
    {
        var run = Directory.CreateDirectory(Path.Combine(roots.Results, folder)).FullName;
        File.WriteAllText(Path.Combine(run, ".run-owned"), string.Empty);
        File.WriteAllText(Path.Combine(run, "manifest.json"), json);
    }

    [Test]
    public void MarginFactor50PassesAnd51IsRefusedClientAndServer()
    {
        // Client side: the bare Workspace input keeps the old max="50" validity hint; the server
        // enforcement below is authoritative because this host is not a form submission.
        var form = File.ReadAllText(Path.Combine(
            BacktestTestSupport.RepoRoot, "WLStyle.Studio", "wwwroot", "workspace", "settings-tab.js"));
        StringAssert.Contains("'wl-margin-factor': 'marginFactor'", form);
        StringAssert.Contains("addField(sizing, 'marginFactor'", form);
        StringAssert.Contains("marginInput.max = '50'", form);

        // Server side: use the real catalog descriptor (not a hand-built applicable:true fixture).
        var roots = BacktestTestSupport.NewScratch("wiring2-margin50");
        var resolver = new RootedPathResolver(roots.Paths);
        var catalog = new StrategyCatalog(roots.Paths, resolver, BacktestTestSupport.FixtureOptions());
        var descriptor = catalog.Find(FixedStrategy);
        Assert.NotNull(descriptor);
        var margin = descriptor!.Capabilities.First(item => item.Key == SettingKeys.Margin);
        Assert.IsTrue(margin.Applicable, "real catalog must open wl-margin-factor for ScoreCard");

        var at50 = BacktestTestSupport.Settings();
        at50.MarginFactor = 50m;
        var okErrors = BacktestValidation.Validate(at50, descriptor, resolver);
        Assert.IsFalse(okErrors.Any(error => error.Field == "marginFactor"),
            "50 must pass: " + string.Join("; ", okErrors.Select(error => error.Field + ": " + error.Message)));

        var at51 = BacktestTestSupport.Settings();
        at51.MarginFactor = 51m;
        var badErrors = BacktestValidation.Validate(at51, descriptor, resolver);
        Assert.IsTrue(badErrors.Any(error => error.Field == "marginFactor"
            && error.Message.Contains("between 1 and 50", StringComparison.Ordinal)),
            "51 must be refused server side with the 1-50 range");
    }

    [Test]
    public void AttributeVersionMismatchIsNotOffered()
    {
        var roots = BacktestTestSupport.NewScratch("wiring2-version");
        var catalog = new StrategyCatalog(roots.Paths, new RootedPathResolver(roots.Paths),
            BacktestTestSupport.FixtureOptions());
        // Reflection keeps this test compiling on the base (the reader type is new).
        var readerType = Type.GetType(
            "QuantConnect.WLStyle.Studio.Backtests.StudioCapabilityReader, QuantConnect.WLStyle.Studio");
        Assert.NotNull(readerType, "the capability reader must exist");
        var method = readerType!.GetMethod("TryReadOptInKeys",
            BindingFlags.Public | BindingFlags.Static, null,
            new[] { typeof(byte[]), typeof(string), typeof(int), typeof(IReadOnlyList<string>).MakeByRefType() }, null);
        Assert.NotNull(method);
        var args = new object[] { File.ReadAllBytes(catalog.AssemblyPath), StudioStrategy, 2, null };
        Assert.IsFalse((bool)method!.Invoke(null, args)!, "a version mismatch must fail closed");
        args[2] = 1;
        Assert.IsTrue((bool)method.Invoke(null, args)!);
        CollectionAssert.Contains((IReadOnlyList<string>)args[3]!, "wl-symbols");
    }

    [Test]
    public void LeftoverDebugEngineAssemblyIsIgnored()
    {
        var roots = BacktestTestSupport.NewScratch("wiring2-debug");
        var fixturesEngine = Path.Combine(roots.Lean, "fixtures", "QuantConnect.Algorithm.WLStyle.dll");
        if (File.Exists(fixturesEngine)) File.Delete(fixturesEngine);
        var debugDir = Path.Combine(roots.Lean, "Algorithm.WLStyle", "bin", "Debug");
        Directory.CreateDirectory(debugDir);
        File.WriteAllText(Path.Combine(debugDir, "QuantConnect.Algorithm.WLStyle.dll"), "not an assembly");
        var options = new BacktestRunOptions
        {
            LauncherConfig = "fixtures/base-config.json",
            AlgorithmAssembly = "fixtures/QuantConnect.Algorithm.CSharp.dll",
            LauncherAssembly = "fixtures/hang-launcher.py"
        };
        var catalog = new StrategyCatalog(roots.Paths, new RootedPathResolver(roots.Paths), options);
        Assert.AreEqual(0, catalog.ReadContractVersion(), "the Debug probe must be ignored (fail closed)");
    }

    [Test]
    public async Task PublishedLowercaseSymbolDefaultIsAccepted()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("wiring2-spy"));
        var studio = await GetJson(host, "/api/strategies/" + StudioStrategy);
        var symbols = studio.GetProperty("capabilities").EnumerateArray()
            .First(item => item.GetProperty("key").GetString() == "wl-symbols")
            .GetProperty("fixedValue").GetString();
        StringAssert.Contains("spy", symbols);
        var id = await Start(host, new
        {
            strategy = StudioStrategy, dataset = "local-lean", symbols = new[] { symbols },
            resolution = "Minute", startDate = "2013-10-07", endDate = "2013-10-11",
            startingCapital = 100000m, marginFactor = 1m, sizer = "Quantity",
            commissionPerShare = 0m, slippagePercent = 0m,
            parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        });
        Assert.IsNotEmpty(id);
    }

    [Test]
    public async Task ChangedSizerWithBlankAmountIsRejected()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("wiring2-sizer"));
        var errors = await Rejected(host, new
        {
            strategy = StudioStrategy, dataset = "local-lean", symbols = new[] { "SPY" },
            resolution = "Minute", startDate = "2013-10-07", endDate = "2013-10-11",
            startingCapital = 100000m, marginFactor = 1m, sizer = "PercentEquity",
            commissionPerShare = 0m, slippagePercent = 0m,
            parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        });
        Assert.IsTrue(HasField(errors.GetProperty("errors"), "sizerAmount", "requires an explicit sizer amount"));
    }

    [Test]
    public async Task ForgedPassedSymbolsAreBoundToTheAdmittingUniverse()
    {
        var roots = BacktestTestSupport.NewScratch("wiring2-sym-universe");
        WriteOwnedManifest(roots, "forged-symbols", ForgedSymbolsManifest("forged-symbols", "MARKERHOST"));
        WriteOwnedManifest(roots, "valid-symbols", ForgedSymbolsManifest("valid-symbols", "SPY"));
        // ParityDemo's fixed universe is iwm,qqq,spy: a single-symbol subset must not be echoed.
        WriteOwnedManifest(roots, "subset-symbols", ForgedParitySymbolsManifest("subset-symbols", "SPY"));
        WriteOwnedManifest(roots, "dup-symbols", ForgedParitySymbolsManifest("dup-symbols", "SPY,SPY,SPY"));
        WriteOwnedManifest(roots, "full-symbols", ForgedParitySymbolsManifest("full-symbols", "IWM,QQQ,SPY"));
        WriteOwnedManifest(roots, "perm-symbols", ForgedParitySymbolsManifest("perm-symbols", "SPY,IWM,QQQ"));
        await using var host = await BacktestHostFixture.StartAsync(roots);
        using (var forged = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs/forged-symbols")))
        {
            var passed = forged.RootElement.GetProperty("passedParameters");
            Assert.IsFalse(passed.TryGetProperty("wl-symbols", out _), "a forged symbol outside the universe must be hidden");
        }
        using (var valid = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs/valid-symbols")))
        {
            var passed = valid.RootElement.GetProperty("passedParameters");
            Assert.AreEqual("SPY", passed.GetProperty("wl-symbols").GetString());
        }
        using (var subset = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs/subset-symbols")))
        {
            var passed = subset.RootElement.GetProperty("passedParameters");
            Assert.IsFalse(passed.TryGetProperty("wl-symbols", out _),
                "a subset of the admitting wl-symbols set must be hidden");
        }
        using (var dupes = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs/dup-symbols")))
        {
            var passed = dupes.RootElement.GetProperty("passedParameters");
            Assert.IsFalse(passed.TryGetProperty("wl-symbols", out _),
                "a duplicate multiset of equal length must be hidden");
        }
        using (var full = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs/full-symbols")))
        {
            var passed = full.RootElement.GetProperty("passedParameters");
            Assert.AreEqual("IWM,QQQ,SPY", passed.GetProperty("wl-symbols").GetString());
        }
        using (var perm = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs/perm-symbols")))
        {
            var passed = perm.RootElement.GetProperty("passedParameters");
            Assert.AreEqual("SPY,IWM,QQQ", passed.GetProperty("wl-symbols").GetString(),
                "the echo must keep the stored order, uppercased, not sort the set");
        }
    }

    [Test]
    public async Task ForgedSymbolsArrayIsNotEchoed()
    {
        var roots = BacktestTestSupport.NewScratch("wiring4-symbols-array");
        WriteOwnedManifest(roots, "forged-array", ForgedSymbolsArrayManifest("forged-array", "[\"MARKERHOST\"]"));
        await using var host = await BacktestHostFixture.StartAsync(roots);
        var list = await host.Client.GetStringAsync("/api/runs");
        StringAssert.DoesNotContain("MARKERHOST", list);
        using (var view = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs/forged-array")))
        {
            var symbols = view.RootElement.GetProperty("symbols");
            Assert.AreEqual(JsonValueKind.Array, symbols.ValueKind);
            Assert.AreEqual(0, symbols.GetArrayLength(), "a forged symbol array must not be echoed");
        }
    }

    [Test]
    public async Task NullSymbolsManifestDoesNotFailListing()
    {
        var roots = BacktestTestSupport.NewScratch("wiring4-null-symbols");
        WriteOwnedManifest(roots, "null-symbols", ForgedSymbolsArrayManifest("null-symbols", "null"));
        await using var host = await BacktestHostFixture.StartAsync(roots);
        var response = await host.Client.GetAsync("/api/runs");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [Test]
    public void EngineAssemblySymlinkEscapeFailsClosed()
    {
        var roots = BacktestTestSupport.NewScratch("wiring4-symlink");
        var engine = Path.Combine(roots.Lean, "fixtures", "QuantConnect.Algorithm.WLStyle.dll");
        var outside = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "tmp", "lean-p5", "gw4-outside-engine.dll");
        File.Copy(Path.Combine(BacktestTestSupport.RepoRoot, "Launcher", "bin", "Release",
            "QuantConnect.Algorithm.WLStyle.dll"), outside, overwrite: true);
        if (File.Exists(engine)) File.Delete(engine);
        File.CreateSymbolicLink(engine, outside);
        var options = new BacktestRunOptions
        {
            LauncherConfig = "fixtures/base-config.json",
            AlgorithmAssembly = "fixtures/QuantConnect.Algorithm.CSharp.dll",
            LauncherAssembly = "fixtures/hang-launcher.py"
        };
        var catalog = new StrategyCatalog(roots.Paths, new RootedPathResolver(roots.Paths), options);
        Assert.AreEqual(0, catalog.ReadContractVersion(), "a symlink escaping the root must fail closed");
    }

    [Test]
    public void EngineDigestChangesWithEngineBytes()
    {
        var roots = BacktestTestSupport.NewScratch("wiring4-engine-digest");
        var options = new BacktestRunOptions
        {
            LauncherConfig = "fixtures/base-config.json",
            AlgorithmAssembly = "fixtures/QuantConnect.Algorithm.CSharp.dll",
            LauncherAssembly = "fixtures/hang-launcher.py"
        };
        var catalog = new StrategyCatalog(roots.Paths, new RootedPathResolver(roots.Paths), options);
        var before = catalog.ReadContract().EngineDigest;
        var engine = Path.Combine(roots.Lean, "fixtures", "QuantConnect.Algorithm.WLStyle.dll");
        File.WriteAllText(engine, "changed engine bytes");
        var after = catalog.ReadContract().EngineDigest;
        Assert.AreNotEqual(before, after, "the engine digest must track the engine DLL bytes");
    }

    [Test]
    public void OversizedAssemblyIsRejected()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "tmp", "gw4-oversized.dll");
        try
        {
            using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.SetLength(StudioCapabilityReader.MaxAssemblyBytes + 1);
            }
            Assert.IsFalse(StudioCapabilityReader.TryReadOptInKeys(path, "X", 1, out _),
                "an assembly over the size ceiling must be rejected");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task ChunkedBodyOverCapIsRejected()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("wiring4-chunked"));
        var csrf = await host.CsrfAsync();
        // Stay valid JSON past the cap so rejection is the size gate, not Malformed JSON.
        // Stream without Content-Length so the chunked MaxRequestBodySize path (and 413→400 map) runs.
        var padding = new string('a', (int)BacktestsEndpoints.MaxBodyBytes + 4096);
        var bytes = System.Text.Encoding.UTF8.GetBytes("{\"strategy\":\"x\",\"pad\":\"" + padding + "\"}");
        using var stream = new MemoryStream(bytes);
        using var content = new StreamContent(stream);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/backtests") { Content = content };
        request.Headers.TransferEncodingChunked = true;
        request.Headers.Add("Origin", "http://localhost");
        request.Headers.Add("Cookie", StudioSecurityMiddleware.CsrfCookie + "=" + csrf);
        request.Headers.Add(StudioSecurityMiddleware.CsrfHeader, csrf);
        var response = await host.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, text);
        StringAssert.Contains("too large", text);
    }

    private static string ForgedSymbolsArrayManifest(string id, string symbolsJson) => $$"""
        {
          "schemaVersion": 2,
          "id": "{{id}}",
          "status": "completed",
          "phase": "completed",
          "strategy": "QuantConnect.Algorithm.CSharp.WLStyle.StudioSmaCrossWLStyle",
          "dataset": "local-lean",
          "symbols": {{symbolsJson}},
          "resolution": "Minute",
          "startDate": "2013-10-07",
          "endDate": "2013-10-11",
          "sizer": "Quantity",
          "parameters": {},
          "passedParameters": {},
          "passedProvenance": "",
          "requested": { "symbols": [], "resolution": "Minute", "start": "2013-10-07", "end": "2013-10-11",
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
    private static string ForgedSymbolsManifest(string id, string symbol) => $$"""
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
          "passedParameters": { "wl-symbols": "{{symbol}}" },
          "passedProvenance": "validated request; written to config/lean.json parameters after the config is durable",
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

    private static string ForgedParitySymbolsManifest(string id, string symbols) => $$"""
        {
          "schemaVersion": 2,
          "id": "{{id}}",
          "status": "completed",
          "phase": "completed",
          "strategy": "QuantConnect.Algorithm.CSharp.WLStyle.WLParityDemo",
          "dataset": "local-lean",
          "symbols": ["IWM","QQQ","SPY"],
          "resolution": "Daily",
          "startDate": "2010-01-01",
          "endDate": "2020-12-31",
          "sizer": "Quantity",
          "parameters": {},
          "passedParameters": { "wl-symbols": "{{symbols}}" },
          "passedProvenance": "validated request; written to config/lean.json parameters after the config is durable",
          "requested": { "symbols": ["IWM","QQQ","SPY"], "resolution": "Daily", "start": "2010-01-01", "end": "2020-12-31",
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
    public async Task ForgedMatchingSymbolsAreNotEchoed()
    {
        var roots = BacktestTestSupport.NewScratch("wiring5-matching");
        WriteOwnedManifest(roots, "forged-match", ForgedMatchingManifest("forged-match"));
        await using var host = await BacktestHostFixture.StartAsync(roots);
        var list = await host.Client.GetStringAsync("/api/runs");
        StringAssert.DoesNotContain("MARKERHOST", list);
        using var view = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs/forged-match"));
        var symbols = view.RootElement.GetProperty("symbols");
        Assert.AreEqual(0, symbols.GetArrayLength(), "a forged symbol array must not be echoed");
        var passed = view.RootElement.GetProperty("passedParameters");
        Assert.IsFalse(passed.TryGetProperty("wl-symbols", out _), "a forged wl-symbols value must be hidden");
    }

    [Test]
    public async Task EngineDigestRecheckAtLaunchFailsBuildChanged()
    {
        var roots = BacktestTestSupport.NewScratch("wiring5-launch-digest");
        await using var host = await BacktestHostFixture.StartAsync(roots);
        var coordinator = host.Services.GetService(typeof(RunCoordinator));
        Assert.NotNull(coordinator, "host-owned coordinator seam missing");
        var gateProp = coordinator!.GetType().GetProperty("Gate");
        Assert.NotNull(gateProp, "deterministic gate seam missing");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<string, Task> gate = async name =>
        {
            if (string.Equals(name, "launch", StringComparison.Ordinal))
            {
                entered.TrySetResult();
                // Replace the engine DLL after admission but before the final launch gate.
                var engine = Path.Combine(roots.Lean, "fixtures", "QuantConnect.Algorithm.WLStyle.dll");
                File.WriteAllText(engine, "changed engine bytes after admission");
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
        Assert.IsFalse(File.Exists(Path.Combine(host.Roots.Results, id, "result.json")), "no child should start");
    }

    private static string ForgedMatchingManifest(string id) => $$"""
        {
          "schemaVersion": 2,
          "id": "{{id}}",
          "status": "completed",
          "phase": "completed",
          "strategy": "QuantConnect.Algorithm.CSharp.WLStyle.StudioSmaCrossWLStyle",
          "dataset": "local-lean",
          "symbols": ["MARKERHOST"],
          "resolution": "Minute",
          "startDate": "2013-10-07",
          "endDate": "2013-10-11",
          "sizer": "Quantity",
          "parameters": {},
          "passedParameters": { "wl-symbols": "MARKERHOST" },
          "passedProvenance": "validated request; written to config/lean.json parameters after the config is durable",
          "requested": { "symbols": ["MARKERHOST"], "resolution": "Minute", "start": "2013-10-07", "end": "2013-10-11",
                         "cash": "100000", "margin": "1", "sizer": "Quantity", "sizerAmount": "",
                         "commission": "0", "slippage": "0", "parameters": {} },
          "effective": { "symbols": "unknown", "resolution": "unknown", "start": "unknown", "end": "unknown",
                         "cash": "unknown", "margin": "unknown", "sizer": "unknown", "commission": "unknown",
                         "slippage": "unknown", "source": "result", "tradedSymbols": "MARKERHOST",
                         "tradedSymbolsSource": "derived from result events/trades; not the configured universe" },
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

}