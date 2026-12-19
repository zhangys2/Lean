using System.Net;
using System.Text.Json;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// GET /api/workspace/parameters (literal AddParameter reading, path refusal, broken syntax never
/// 500) and the run-time parameter gate: a workspace run validates settings.parameters against the
/// parameters derived from the exact compiled snapshot — unknown, non-editable, wrong-type and
/// out-of-range values are 400 with no run, a valid value is admitted.
/// </summary>
[TestFixture]
public class WorkspaceParametersApiTests
{
    private const string StrategySource = "using System.Collections.Generic;\n" +
        "using QuantConnect;\n" +
        "using QuantConnect.Algorithm.WLStyle;\n" +
        "using QuantConnect.Data;\n" +
        "using QuantConnect.Orders;\n" +
        "\n" +
        "namespace WorkspaceStrategies\n" +
        "{\n" +
        "    public sealed class ParamStrategy : WLStrategyBase\n" +
        "    {\n" +
        "        private readonly Dictionary<Symbol, TimeSeries> _fast = new();\n" +
        "        private readonly Dictionary<Symbol, TimeSeries> _slow = new();\n" +
        "\n" +
        "        public override void Initialize()\n" +
        "        {\n" +
        "            SetStartDate(2013, 10, 7);\n" +
        "            SetEndDate(2013, 10, 11);\n" +
        "            SetCash(100000);\n" +
        "            AddEquity(\"SPY\", Resolution.Minute);\n" +
        "        }\n" +
        "\n" +
        "        protected override void Initialize(BarHistory bars)\n" +
        "        {\n" +
        "            var fastPeriod = AddParameter(\"Fast\", 10, 5, 15, 1);\n" +
        "            var slowPeriod = AddParameter(\"Slow\", 30, 20, 50, 1);\n" +
        "            var computed = bars.Symbol.Value.Length;\n" +
        "            var setInCode = AddParameter(\"Computed\", computed, 0, 10, 1);\n" +
        "            _fast.Add(bars.Symbol, WLSeries.SMA(bars.Close, fastPeriod));\n" +
        "            _slow.Add(bars.Symbol, WLSeries.SMA(bars.Close, slowPeriod));\n" +
        "        }\n" +
        "\n" +
        "        protected override void Execute(BarHistory bars, int idx)\n" +
        "        {\n" +
        "            if (idx == 0)\n" +
        "            {\n" +
        "                return;\n" +
        "            }\n" +
        "            if (_fast[bars.Symbol].CrossesOver(_slow[bars.Symbol], idx)\n" +
        "                && !HasOpenPosition(bars, PositionType.Long))\n" +
        "            {\n" +
        "                PlaceTrade(bars, TransactionType.Buy, OrderType.Market, 1m, signalName: \"SMA crossover\");\n" +
        "            }\n" +
        "            else if (_fast[bars.Symbol].CrossesUnder(_slow[bars.Symbol], idx)\n" +
        "                && HasOpenPosition(bars, PositionType.Long))\n" +
        "            {\n" +
        "                ClosePosition(bars, \"SMA crossunder\");\n" +
        "            }\n" +
        "        }\n" +
        "    }\n" +
        "}\n";

    private static string RealDotnet()
    {
        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet");
        return Path.Combine(dotnetRoot, "dotnet");
    }

    private static async Task<BacktestHostFixture> StartHost(BacktestRoots roots, bool realCompile)
    {
        WorkspaceRunApiTests.AddRunReferences(roots, real: realCompile);
        var dotnet = realCompile
            ? RealDotnet()
            : WorkspaceRunApiTests.WriteFakeDotnet(roots, "exit 0");
        if (realCompile && !File.Exists(dotnet))
        {
            Assert.Inconclusive("real dotnet not found: " + dotnet);
        }
        var overrides = WorkspaceRunApiTests.EditorOverrides(roots, dotnet);
        if (realCompile)
        {
            overrides["Studio:Editor:TimeoutSeconds"] = "300";
        }
        return await BacktestHostFixture.StartAsync(roots, overrides);
    }

    /// <summary>
    /// A host with the real engine references (the semantic parameter analysis binds against
    /// them) but a fake dotnet: no compile is needed for the parameters endpoint.
    /// </summary>
    private static async Task<BacktestHostFixture> StartHostWithRealReferences(BacktestRoots roots)
    {
        var launcherDir = Path.Combine(BacktestTestSupport.RepoRoot, "Launcher", "bin", "Release");
        if (!File.Exists(Path.Combine(launcherDir, "QuantConnect.Algorithm.WLStyle.dll")))
        {
            Assert.Inconclusive("Release solution not built");
        }
        WorkspaceRunApiTests.AddRunReferences(roots, real: true);
        var dotnet = WorkspaceRunApiTests.WriteFakeDotnet(roots, "exit 0");
        return await BacktestHostFixture.StartAsync(roots, WorkspaceRunApiTests.EditorOverrides(roots, dotnet));
    }

    private static async Task<JsonDocument> GetParameters(BacktestHostFixture host, string path)
    {
        var response = await host.Client.GetAsync("/api/workspace/parameters?path=" + Uri.EscapeDataString(path));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task GetListsLiteralParametersWithSourceHash()
    {
        var roots = BacktestTestSupport.NewScratch("ws-params-get");
        File.WriteAllText(Path.Combine(roots.Strategy, "Param.cs"), StrategySource);
        await using var host = await StartHostWithRealReferences(roots);

        using var document = await GetParameters(host, "Param.cs");
        var root = document.RootElement;
        Assert.AreEqual("Param.cs", root.GetProperty("path").GetString());
        Assert.AreEqual("WorkspaceStrategies.ParamStrategy", root.GetProperty("strategy").GetString());
        Assert.AreEqual(await WorkspaceRunApiTests.SourceHashOf(host, "Param.cs"),
            root.GetProperty("sourceHash").GetString());
        var parameters = root.GetProperty("parameters").EnumerateArray()
            .ToDictionary(item => item.GetProperty("name").GetString()!, StringComparer.Ordinal);
        Assert.That(parameters.Keys, Is.EqualTo(new[] { "Computed", "Fast", "Slow" }));
        Assert.AreEqual("int", parameters["Fast"].GetProperty("type").GetString());
        Assert.AreEqual("10", parameters["Fast"].GetProperty("default").GetString());
        Assert.AreEqual(5m, parameters["Fast"].GetProperty("min").GetDecimal());
        Assert.AreEqual(15m, parameters["Fast"].GetProperty("max").GetDecimal());
        Assert.AreEqual(1m, parameters["Fast"].GetProperty("step").GetDecimal());
        Assert.IsTrue(parameters["Fast"].GetProperty("editable").GetBoolean());
        Assert.IsFalse(parameters["Computed"].GetProperty("editable").GetBoolean());
        Assert.AreEqual("set in code", parameters["Computed"].GetProperty("reason").GetString());
    }

    [Test]
    public async Task GetRefusesBadPathsAndBrokenSyntaxNever500s()
    {
        var roots = BacktestTestSupport.NewScratch("ws-params-paths");
        File.WriteAllText(Path.Combine(roots.Strategy, "Param.cs"), StrategySource);
        File.WriteAllText(Path.Combine(roots.Strategy, "Broken.cs"),
            "namespace WorkspaceStrategies { public sealed class Broken : WLStrategyBase {\n" +
            "    public override void Initialize() { var x = (( ; } }\n");
        await using var host = await StartHostWithRealReferences(roots);

        foreach (var path in new[] { "../escape.cs", "/absolute.cs", ".studio/secret.cs", "sub/.git/x.cs", "Param.txt" })
        {
            var response = await host.Client.GetAsync(
                "/api/workspace/parameters?path=" + Uri.EscapeDataString(path));
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, path);
        }
        var missing = await host.Client.GetAsync("/api/workspace/parameters?path=nope.cs");
        Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
        var noPath = await host.Client.GetAsync("/api/workspace/parameters");
        Assert.AreEqual(HttpStatusCode.BadRequest, noPath.StatusCode);

        var broken = await host.Client.GetAsync("/api/workspace/parameters?path=Broken.cs");
        Assert.AreEqual(HttpStatusCode.OK, broken.StatusCode,
            "broken syntax must not cause a 500: " + await broken.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task GetReturnsAClearReasonWhenThereAreSeveralStrategies()
    {
        var roots = BacktestTestSupport.NewScratch("ws-params-reason");
        File.WriteAllText(Path.Combine(roots.Strategy, "Two.cs"),
            "using QuantConnect.Algorithm.WLStyle;\n" +
            "namespace WorkspaceStrategies\n" +
            "{\n" +
            "    public sealed class One : WLStrategyBase { }\n" +
            "    public sealed class Two : WLStrategyBase { }\n" +
            "}\n");
        await using var host = await StartHostWithRealReferences(roots);

        using var document = await GetParameters(host, "Two.cs");
        var root = document.RootElement;
        Assert.AreEqual(JsonValueKind.Null, root.GetProperty("strategy").ValueKind);
        Assert.IsFalse(string.IsNullOrEmpty(root.GetProperty("reason").GetString()),
            "several strategies carry a clear reason");
        Assert.AreEqual(0, root.GetProperty("parameters").GetArrayLength(),
            "no editable rows are returned");
    }

    [Test]
    public async Task UnknownParameterIs400AndNoRun()
    {
        var roots = BacktestTestSupport.NewScratch("ws-params-unknown");
        File.WriteAllText(Path.Combine(roots.Strategy, "Param.cs"), StrategySource);
        await using var host = await StartHost(roots, realCompile: true);
        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Param.cs");

        var response = await WorkspaceRunApiTests.PostRun(host, "Param.cs", hash,
            new BacktestSettings
            {
                Dataset = "local-lean",
                Parameters = new Dictionary<string, string> { ["Nope"] = "1" }
            });

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode,
            await response.Content.ReadAsStringAsync());
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(document.RootElement.GetProperty("errors").EnumerateArray().Any(item =>
            item.GetProperty("field").GetString() == "parameters"));
        await AssertNoRuns(host);
    }

    [Test]
    public async Task NonEditableParameterIs400AndNoRun()
    {
        var roots = BacktestTestSupport.NewScratch("ws-params-setincode");
        File.WriteAllText(Path.Combine(roots.Strategy, "Param.cs"), StrategySource);
        await using var host = await StartHost(roots, realCompile: true);
        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Param.cs");

        var response = await WorkspaceRunApiTests.PostRun(host, "Param.cs", hash,
            new BacktestSettings
            {
                Dataset = "local-lean",
                Parameters = new Dictionary<string, string> { ["Computed"] = "3" }
            });

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode,
            await response.Content.ReadAsStringAsync());
        await AssertNoRuns(host);
    }

    [Test]
    public async Task OutOfRangeAndWrongTypeAre400AndNoRun()
    {
        var roots = BacktestTestSupport.NewScratch("ws-params-range");
        File.WriteAllText(Path.Combine(roots.Strategy, "Param.cs"), StrategySource);
        await using var host = await StartHost(roots, realCompile: true);
        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Param.cs");

        var outOfRange = await WorkspaceRunApiTests.PostRun(host, "Param.cs", hash,
            new BacktestSettings
            {
                Dataset = "local-lean",
                Parameters = new Dictionary<string, string> { ["Fast"] = "100" }
            });
        Assert.AreEqual(HttpStatusCode.BadRequest, outOfRange.StatusCode,
            await outOfRange.Content.ReadAsStringAsync());

        var wrongType = await WorkspaceRunApiTests.PostRun(host, "Param.cs", hash,
            new BacktestSettings
            {
                Dataset = "local-lean",
                Parameters = new Dictionary<string, string> { ["Fast"] = "1.5" }
            });
        Assert.AreEqual(HttpStatusCode.BadRequest, wrongType.StatusCode,
            await wrongType.Content.ReadAsStringAsync());

        await AssertNoRuns(host);
    }

    [Test]
    public async Task ValidParameterValueIsAdmitted()
    {
        var roots = BacktestTestSupport.NewScratch("ws-params-valid");
        File.WriteAllText(Path.Combine(roots.Strategy, "Param.cs"), StrategySource);
        await using var host = await StartHost(roots, realCompile: true);
        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Param.cs");

        var response = await WorkspaceRunApiTests.PostRun(host, "Param.cs", hash,
            new BacktestSettings
            {
                Dataset = "local-lean",
                Parameters = new Dictionary<string, string> { ["Fast"] = "8", ["Slow"] = "25" }
            });

        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode,
            await response.Content.ReadAsStringAsync());
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var id = document.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 60);
        Assert.AreEqual(RunStatus.Completed, manifest.Status,
            "failed: " + manifest.FailureCode + " " + manifest.FailureReason);
        Assert.AreEqual("8", manifest.Parameters["Fast"]);
        Assert.AreEqual("25", manifest.Parameters["Slow"]);
    }

    [Test]
    public async Task DuplicateAndCaseDifferingNamesAreListedButNeverBlockARun()
    {
        var roots = BacktestTestSupport.NewScratch("ws-params-collide");
        File.WriteAllText(Path.Combine(roots.Strategy, "Collide.cs"),
            "using QuantConnect;\n" +
            "using QuantConnect.Algorithm.WLStyle;\n" +
            "namespace WorkspaceStrategies\n" +
            "{\n" +
            "    public sealed class CollideStrategy : WLStrategyBase\n" +
            "    {\n" +
            "        public override void Initialize()\n" +
            "        {\n" +
            "            SetStartDate(2013, 10, 7);\n" +
            "            SetEndDate(2013, 10, 11);\n" +
            "            SetCash(100000);\n" +
            "            AddEquity(\"SPY\", Resolution.Minute);\n" +
            "        }\n" +
            "        protected override void Initialize(BarHistory bars)\n" +
            "        {\n" +
            "            var a = AddParameter(\"Fast\", 10, 5, 15, 1);\n" +
            "            var b = AddParameter(\"Fast\", 10, 5, 15, 1);\n" +
            "            var c = AddParameter(\"fast\", 5, 1, 20, 1);\n" +
            "        }\n" +
            "        protected override void Execute(BarHistory bars, int idx)\n" +
            "        {\n" +
            "        }\n" +
            "    }\n" +
            "}\n");
        await using var host = await StartHost(roots, realCompile: true);

        // The listing shows one row per exact name; the case-differing name is separate,
        // both not editable with a reason.
        using var document = await GetParameters(host, "Collide.cs");
        var parameters = document.RootElement.GetProperty("parameters").EnumerateArray()
            .ToDictionary(item => item.GetProperty("name").GetString()!, StringComparer.Ordinal);
        Assert.That(parameters.Keys, Is.EqualTo(new[] { "Fast", "fast" }));
        Assert.IsFalse(parameters["Fast"].GetProperty("editable").GetBoolean());
        Assert.AreEqual("duplicate parameter name", parameters["Fast"].GetProperty("reason").GetString());
        Assert.IsFalse(parameters["fast"].GetProperty("editable").GetBoolean());
        Assert.IsTrue(parameters["fast"].GetProperty("reason").GetString()!.Contains("case"),
            "the case-differing row carries a reason");

        // A run with no supplied parameters is not blocked by any of them.
        var hash = await WorkspaceRunApiTests.SourceHashOf(host, "Collide.cs");
        var response = await WorkspaceRunApiTests.PostRun(host, "Collide.cs", hash,
            new BacktestSettings { Dataset = "local-lean" });
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode,
            await response.Content.ReadAsStringAsync());
        using var runDocument = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var id = runDocument.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 60);
        Assert.AreEqual(RunStatus.Completed, manifest.Status,
            "failed: " + manifest.FailureCode + " " + manifest.FailureReason);
    }

    [Test]
    public async Task GetListsTheReleaseParametersEvenWhenTheEditorConfigurationIsDebug()
    {
        // The listing parses with the Release symbols a workspace run build uses, not the
        // editor's own configuration: with the editor configuration at its Debug default, an
        // #if RELEASE parameter is listed and an #if DEBUG one is not — exactly what the run
        // gate validates against.
        var roots = BacktestTestSupport.NewScratch("ws-params-config");
        File.WriteAllText(Path.Combine(roots.Strategy, "Config.cs"),
            "using QuantConnect;\n" +
            "using QuantConnect.Algorithm.WLStyle;\n" +
            "using QuantConnect.Data;\n" +
            "namespace WorkspaceStrategies\n" +
            "{\n" +
            "    public sealed class ConfigStrategy : WLStrategyBase\n" +
            "    {\n" +
            "        public override void Initialize()\n" +
            "        {\n" +
            "            SetStartDate(2013, 10, 7);\n" +
            "            SetEndDate(2013, 10, 11);\n" +
            "            SetCash(100000);\n" +
            "            AddEquity(\"SPY\", Resolution.Minute);\n" +
            "        }\n" +
            "        protected override void Initialize(BarHistory bars)\n" +
            "        {\n" +
            "#if RELEASE\n" +
            "            var rel = AddParameter(\"Rel\", 10, 5, 15, 1);\n" +
            "#endif\n" +
            "#if DEBUG\n" +
            "            var dbg = AddParameter(\"Dbg\", 10, 5, 15, 1);\n" +
            "#endif\n" +
            "        }\n" +
            "        protected override void Execute(BarHistory bars, int idx)\n" +
            "        {\n" +
            "        }\n" +
            "    }\n" +
            "}\n");
        await using var host = await StartHostWithRealReferences(roots);

        using var document = await GetParameters(host, "Config.cs");
        var names = document.RootElement.GetProperty("parameters").EnumerateArray()
            .Select(item => item.GetProperty("name").GetString()).ToArray();
        Assert.That(names, Is.EqualTo(new[] { "Rel" }),
            "the listing follows the Release run build, not the Debug editor default");
    }

    [Test]
    public async Task GetRefusesRenamePendingPathsWith409()
    {
        // While a rename record that could not be finished is on disk, the parameters endpoint
        // answers 409 rename-pending for its two paths — not a 404, and not a listing of a
        // half-moved strategy. Other paths keep working.
        var roots = BacktestTestSupport.NewScratch("ws-params-rename-pending");
        File.WriteAllText(Path.Combine(roots.Strategy, "A.cs"), StrategySource);
        File.WriteAllText(Path.Combine(roots.Strategy, "Other.cs"),
            StrategySource.Replace("ParamStrategy", "OtherStrategy"));
        WritePendingRenameRecord(roots, from: "A.cs", to: "sub/B.cs");
        // Finishing fails: the target directory exists but is not writable, so the move fails.
        var sub = Path.Combine(roots.Strategy, "sub");
        Directory.CreateDirectory(sub);
        var mode = File.GetUnixFileMode(sub);
#pragma warning disable CA1416 // tests run on the Linux box only
        File.SetUnixFileMode(sub, UnixFileMode.UserRead | UnixFileMode.UserExecute);
#pragma warning restore CA1416
        try
        {
            await using var host = await StartHostWithRealReferences(roots);
            foreach (var path in new[] { "A.cs", "sub/B.cs" })
            {
                var response = await host.Client.GetAsync(
                    "/api/workspace/parameters?path=" + Uri.EscapeDataString(path));
                Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode,
                    path + ": " + await response.Content.ReadAsStringAsync());
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Assert.AreEqual("rename-pending", body.RootElement.GetProperty("error").GetString());
            }

            // An unrelated path still lists its parameters.
            using var other = await GetParameters(host, "Other.cs");
            Assert.AreEqual("WorkspaceStrategies.OtherStrategy",
                other.RootElement.GetProperty("strategy").GetString());
        }
        finally
        {
#pragma warning disable CA1416 // tests run on the Linux box only
            File.SetUnixFileMode(sub, mode);
#pragma warning restore CA1416
        }

        // Recovery: once the obstacle is gone the next operation finishes the rename, so the old
        // path is a 404 and the new path lists normally.
        await using (var host = await StartHostWithRealReferences(roots))
        {
            var oldPath = await host.Client.GetAsync(
                "/api/workspace/parameters?path=" + Uri.EscapeDataString("A.cs"));
            Assert.AreEqual(HttpStatusCode.NotFound, oldPath.StatusCode);
            using var moved = await GetParameters(host, "sub/B.cs");
            Assert.AreEqual("WorkspaceStrategies.ParamStrategy",
                moved.RootElement.GetProperty("strategy").GetString());
        }
    }

    /// <summary>
    /// Writes a rename recovery record at .studio/rename.json whose source hash matches the real
    /// file, so a finish attempt gets as far as the move (and fails there, not as "broken").
    /// </summary>
    private static void WritePendingRenameRecord(BacktestRoots roots, string from, string to)
    {
        var studio = Path.Combine(roots.Strategy, ".studio");
        Directory.CreateDirectory(studio);
        string hash;
        using (var sha = System.Security.Cryptography.SHA256.Create())
        {
            hash = Convert.ToHexString(sha.ComputeHash(
                File.ReadAllBytes(Path.Combine(roots.Strategy, from)))).ToLowerInvariant();
        }
        File.WriteAllText(Path.Combine(studio, "rename.json"),
            "{\"from\":\"" + from + "\",\"to\":\"" + to + "\",\"sourceHash\":\"" + hash +
            "\",\"settingsHash\":null}");
    }

    private static async Task AssertNoRuns(BacktestHostFixture host)
    {
        var runs = await host.Client.GetAsync("/api/runs");
        using var runsDocument = JsonDocument.Parse(await runs.Content.ReadAsStringAsync());
        Assert.AreEqual(0, runsDocument.RootElement.GetArrayLength(), "no run folder may be created");
    }

    /// <summary>
    /// The parameters endpoint also returns the strategy's setting capabilities, read from its
    /// WLStudioCapabilities attribute in the semantic model and mapped by the same code the
    /// catalog uses: declared opt-in keys are applicable, undeclared ones are not (with the
    /// reason), base keys are applicable, resolution never is. A strategy without the attribute,
    /// a file without a strategy class, a declaration with an unknown contract version, and a
    /// declaration that is present but cannot be decoded leave capabilities null so the page
    /// keeps the settings enabled and the run check decides.
    /// </summary>
    [Test]
    public async Task GetReturnsTheStrategyCapabilitiesFromItsAttribute()
    {
        var roots = BacktestTestSupport.NewScratch("ws-params-capabilities");
        // A strategy that declares the opt-in keys, like the template does.
        File.WriteAllText(Path.Combine(roots.Strategy, "Declared.cs"), StrategySource.Replace(
            "    public sealed class ParamStrategy : WLStrategyBase\n",
            "    [WLStudioCapabilities(1, \"wl-symbols\", \"wl-sizer\")]\n" +
            "    public sealed class ParamStrategy : WLStrategyBase\n"));
        // The same strategy without any declaration.
        File.WriteAllText(Path.Combine(roots.Strategy, "Undeclared.cs"), StrategySource);
        // A declaration against an unknown contract version is unreadable.
        File.WriteAllText(Path.Combine(roots.Strategy, "WrongVersion.cs"), StrategySource.Replace(
            "    public sealed class ParamStrategy : WLStrategyBase\n",
            "    [WLStudioCapabilities(99, \"wl-symbols\")]\n" +
            "    public sealed class ParamStrategy : WLStrategyBase\n"));
        // A declaration that is present but cannot be decoded as the engine's (int, string[]):
        // the keys argument is not a constant, so the compiler cannot bind it (CS0182) and the
        // semantic read cannot decode the declaration. It must not be mistaken for no declaration.
        File.WriteAllText(Path.Combine(roots.Strategy, "Unreadable.cs"), StrategySource.Replace(
            "    public sealed class ParamStrategy : WLStrategyBase\n    {\n",
            "    [WLStudioCapabilities(1, DeclaredKeys)]\n" +
            "    public sealed class ParamStrategy : WLStrategyBase\n    {\n" +
            "        private static readonly string[] DeclaredKeys = { \"wl-symbols\" };\n"));
        // No strategy class at all.
        File.WriteAllText(Path.Combine(roots.Strategy, "Plain.cs"), "public class Plain { }\n");
        await using var host = await StartHostWithRealReferences(roots);

        using var declared = await GetParameters(host, "Declared.cs");
        var declaredCapabilities = declared.RootElement.GetProperty("capabilities").EnumerateArray()
            .ToDictionary(item => item.GetProperty("key").GetString()!, StringComparer.Ordinal);
        Assert.AreEqual(10, declaredCapabilities.Count, "one capability per setting key");
        Assert.IsTrue(declaredCapabilities["wl-symbols"].GetProperty("applicable").GetBoolean(),
            "the declared opt-in key is applicable");
        Assert.IsTrue(declaredCapabilities["wl-sizer"].GetProperty("applicable").GetBoolean());
        Assert.IsFalse(declaredCapabilities["wl-sizer-amount"].GetProperty("applicable").GetBoolean(),
            "an opt-in key the declaration does not name is not applicable");
        Assert.IsFalse(string.IsNullOrEmpty(
            declaredCapabilities["wl-sizer-amount"].GetProperty("reason").GetString()),
            "a not-applicable key carries the reason");
        Assert.IsTrue(declaredCapabilities["wl-cash"].GetProperty("applicable").GetBoolean(),
            "a base key is applicable");
        Assert.IsTrue(declaredCapabilities["wl-start"].GetProperty("applicable").GetBoolean());
        Assert.IsFalse(declaredCapabilities["wl-resolution"].GetProperty("applicable").GetBoolean(),
            "resolution has no engine override key");

        using var undeclared = await GetParameters(host, "Undeclared.cs");
        var undeclaredCapabilities = undeclared.RootElement.GetProperty("capabilities").EnumerateArray()
            .ToDictionary(item => item.GetProperty("key").GetString()!, StringComparer.Ordinal);
        Assert.IsFalse(undeclaredCapabilities["wl-symbols"].GetProperty("applicable").GetBoolean(),
            "without a declaration the opt-in keys are not applicable");
        Assert.IsTrue(undeclaredCapabilities["wl-cash"].GetProperty("applicable").GetBoolean(),
            "base keys stay applicable");

        using var wrongVersion = await GetParameters(host, "WrongVersion.cs");
        Assert.AreEqual(JsonValueKind.Null, wrongVersion.RootElement.GetProperty("capabilities").ValueKind,
            "a declaration against an unknown contract version is unreadable: capabilities null");

        using var unreadable = await GetParameters(host, "Unreadable.cs");
        Assert.AreEqual(JsonValueKind.Null, unreadable.RootElement.GetProperty("capabilities").ValueKind,
            "an attribute that is present but cannot be decoded gives capabilities null, not a " +
            "not-declared mapping that would disable the fields as not supported");
        Assert.AreEqual("WorkspaceStrategies.ParamStrategy",
            unreadable.RootElement.GetProperty("strategy").GetString(),
            "the strategy itself is still found behind the unreadable declaration");

        using var plain = await GetParameters(host, "Plain.cs");
        Assert.AreEqual(JsonValueKind.Null, plain.RootElement.GetProperty("capabilities").ValueKind,
            "no strategy class: capabilities null, the settings stay enabled");
    }

    /// <summary>
    /// The scorecard switch key is reserved: a strategy knob of that name is listed read-only with
    /// the reserved reason, so the form never offers it and a request carrying it is refused.
    /// </summary>
    [Test]
    public async Task ScoreCardSwitchKnobIsListedReadOnlyAsReserved()
    {
        var roots = BacktestTestSupport.NewScratch("ws-params-scorecard-knob");
        File.WriteAllText(Path.Combine(roots.Strategy, "Knob.cs"), StrategySource.Replace(
            "            var fastPeriod = AddParameter(\"Fast\", 10, 5, 15, 1);\n",
            "            var fastPeriod = AddParameter(\"Fast\", 10, 5, 15, 1);\n" +
            "            var knob = AddParameter(\"wl-scorecard\", 1, 0, 2, 1);\n"));
        await using var host = await StartHostWithRealReferences(roots);

        using var document = await GetParameters(host, "Knob.cs");
        var parameters = document.RootElement.GetProperty("parameters").EnumerateArray()
            .ToDictionary(item => item.GetProperty("name").GetString()!, StringComparer.Ordinal);
        Assert.IsTrue(parameters.ContainsKey("wl-scorecard"), "the knob is listed");
        Assert.IsFalse(parameters["wl-scorecard"].GetProperty("editable").GetBoolean(),
            "the reserved knob is not editable");
        Assert.AreEqual(global::WLStyle.Studio.Editor.WorkspaceParameters.ReservedScoreCardReason,
            parameters["wl-scorecard"].GetProperty("reason").GetString());
    }
}
