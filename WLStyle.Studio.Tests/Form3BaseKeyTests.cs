using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// P5-H form v3: base keys open for verified WLStrategyBase strategies. Each new assertion fails
/// on origin/master where base keys stay non-applicable and unpublished strategies are not runnable.
/// </summary>
[TestFixture]
public class Form3BaseKeyTests
{
    private const string SmaCross = "QuantConnect.Algorithm.CSharp.WLStyle.SmaCrossWLStyle";
    private const string NoPublished = "QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4HooksRegressionAlgorithm";

    private static Dictionary<string, string> RealEngineOverrides()
    {
        var dotnet = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".dotnet", "dotnet");
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Studio:Roots:LeanCheckout"] = BacktestTestSupport.RepoRoot,
            ["Studio:Roots:Data"] = Path.Combine(BacktestTestSupport.RepoRoot, "Data"),
            ["Studio:Backtests:LauncherKind"] = "dotnet",
            ["Studio:Backtests:LauncherAssembly"] = "Launcher/bin/Release/QuantConnect.Lean.Launcher.dll",
            ["Studio:Backtests:LauncherConfig"] = "Launcher/config.json",
            ["Studio:Backtests:AlgorithmAssembly"] = "Launcher/bin/Release/QuantConnect.Algorithm.CSharp.dll",
            ["Studio:Backtests:WorkingDirectory"] = "Launcher/bin/Release",
            ["Studio:Backtests:DotnetPath"] = dotnet,
            ["Studio:Backtests:TimeoutSeconds"] = "180"
        };
    }

    private static BacktestSettings SmaSettings() => new()
    {
        Strategy = SmaCross,
        Dataset = "local-lean",
        Symbols = new[] { "SPY" },
        Resolution = "Minute",
        StartDate = "2013-10-07",
        EndDate = "2013-10-11",
        StartingCapital = 100000m,
        MarginFactor = 1m,
        Sizer = "Quantity",
        CommissionPerShare = 0m,
        SlippagePercent = 0m
    };

    [Test]
    public void CatalogOpensBaseKeysForVerifiedWlStrategyBaseTypes()
    {
        var roots = BacktestTestSupport.NewScratch("form3-catalog");
        var catalog = new StrategyCatalog(roots.Paths, new Security.RootedPathResolver(roots.Paths),
            BacktestTestSupport.FixtureOptions());
        var sma = catalog.Find(SmaCross);
        Assert.NotNull(sma);
        Assert.IsTrue(sma!.Runnable, sma.RunnableReason);
        foreach (var key in SettingKeys.BaseKeys)
        {
            var capability = sma.Capabilities.First(item => item.Key == key);
            Assert.IsTrue(capability.Applicable, key + " must be applicable");
            Assert.IsNotNull(capability.FixedValue, key + " has a published fixed value for SmaCross");
        }

        var hooks = catalog.Find(NoPublished);
        Assert.NotNull(hooks);
        Assert.IsTrue(hooks!.Runnable, hooks.RunnableReason);
        var cash = hooks.Capabilities.First(item => item.Key == SettingKeys.Cash);
        Assert.IsTrue(cash.Applicable);
        Assert.IsNull(cash.FixedValue);
        Assert.AreEqual(StrategyCatalog.StrategyDefaultUnpublished, cash.Reason);

        var bytes = File.ReadAllBytes(catalog.AssemblyPath);
        Assert.IsTrue(StrategyCatalog.DerivesFromWlStrategyBase(bytes, SmaCross));
        Assert.IsFalse(StrategyCatalog.DerivesFromWlStrategyBase(bytes, "System.Object"),
            "a type outside the assembly must fail closed");
        Assert.IsFalse(StrategyCatalog.DerivesFromWlStrategyBase(bytes,
                "QuantConnect.Algorithm.CSharp.BasicTemplateDailyAlgorithm"),
            "a public QCAlgorithm in the same assembly that is not WLStrategyBase must fail closed");
    }

    [Test]
    public void UnverifiableContractOffersNoBaseKeys()
    {
        var roots = BacktestTestSupport.NewScratch("form3-unverifiable");
        var options = new BacktestRunOptions
        {
            LauncherConfig = "fixtures/base-config.json",
            AlgorithmAssembly = "fixtures/QuantConnect.Algorithm.CSharp.dll",
            LauncherAssembly = "fixtures/hang-launcher.py",
            ContractVersionOverride = 0
        };
        var catalog = new StrategyCatalog(roots.Paths, new Security.RootedPathResolver(roots.Paths), options);
        var sma = catalog.Find(SmaCross);
        Assert.NotNull(sma);
        Assert.IsFalse(sma!.Runnable);
        foreach (var key in SettingKeys.BaseKeys)
        {
            var capability = sma.Capabilities.First(item => item.Key == key);
            Assert.IsFalse(capability.Applicable, key);
            Assert.AreEqual(StrategyCatalog.UnknownCapability, capability.Reason);
        }
    }

    [Test]
    public async Task BlankOverridesAreNotPassedAndUnpublishedStrategyStarts()
    {
        await using var host = await BacktestHostFixture.StartAsync(BacktestTestSupport.NewScratch("form3-blank"));
        // What the form can send for an unpublished strategy: strategy + dataset only.
        var settings = new BacktestSettings
        {
            Strategy = NoPublished,
            Dataset = "local-lean"
        };
        var response = await host.PostAsync("/api/backtests", settings);
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync());
        using var started = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var id = started.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 60);
        Assert.AreEqual(RunStatus.Completed, manifest.Status, manifest.FailureCode);
        using var view = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs/" + id));
        var passed = view.RootElement.GetProperty("passedParameters");
        Assert.AreEqual(JsonValueKind.Object, passed.ValueKind);
        Assert.IsFalse(passed.EnumerateObject().Any(),
            "a blank request must not record wl-* overrides: " + passed);
        Assert.AreEqual(JsonValueKind.Null, view.RootElement.GetProperty("startingCapital").ValueKind,
            "omitted cash must project as null, not 0");
        Assert.AreEqual(JsonValueKind.Null, view.RootElement.GetProperty("commissionPerShare").ValueKind,
            "omitted commission must project as null, not 0");
    }

    [Test]
    public void FormRequiredFlagsFollowDescriptorForUnpublishedKeys()
    {
        var roots = BacktestTestSupport.NewScratch("form3-required");
        var catalog = new StrategyCatalog(roots.Paths, new Security.RootedPathResolver(roots.Paths),
            BacktestTestSupport.FixtureOptions());
        var hooks = catalog.Find(NoPublished);
        Assert.NotNull(hooks);
        foreach (var key in new[] { SettingKeys.Symbols, SettingKeys.Resolution, SettingKeys.Sizer })
        {
            var capability = hooks!.Capabilities.First(item => item.Key == key);
            Assert.IsFalse(capability.Applicable, key);
            Assert.IsNull(capability.FixedValue, key);
            Assert.IsTrue(BacktestValidation.IsUnpublishedNonApplicable(hooks, key), key);
        }
        var form = File.ReadAllText(Path.Combine(
            BacktestTestSupport.RepoRoot, "WLStyle.Studio", "wwwroot", "backtest", "index.html"));
        StringAssert.DoesNotContain("id=\"symbols\" name=\"symbols\" value=\"SPY\" required", form);
        var script = File.ReadAllText(Path.Combine(
            BacktestTestSupport.RepoRoot, "WLStyle.Studio", "wwwroot", "backtest", "backtest.js"));
        StringAssert.Contains("element.required = capability.applicable || capability.fixedValue != null", script);
    }

    [Test]
    public async Task EffectiveWindowShortenOnlyAndClearedPublishedDatesStillDataGated()
    {
        var roots = BacktestTestSupport.NewScratch("form3-window");
        await using var host = await BacktestHostFixture.StartAsync(roots);

        // One-sided start after the fixed end (published end 2013-10-11).
        var afterEnd = SmaSettings();
        afterEnd.StartDate = "2013-10-12";
        afterEnd.EndDate = null;
        var afterResponse = await host.PostAsync("/api/backtests", afterEnd);
        Assert.AreEqual(HttpStatusCode.BadRequest, afterResponse.StatusCode, await afterResponse.Content.ReadAsStringAsync());
        using (var body = JsonDocument.Parse(await afterResponse.Content.ReadAsStringAsync()))
        {
            Assert.IsTrue(body.RootElement.GetProperty("errors").EnumerateArray()
                .Any(error => error.GetProperty("field").GetString() is "startDate" or "dateRange"));
        }

        // End past the published end inside a plausible minute window.
        var pastEnd = SmaSettings();
        pastEnd.EndDate = "2013-10-18";
        var pastResponse = await host.PostAsync("/api/backtests", pastEnd);
        Assert.AreEqual(HttpStatusCode.BadRequest, pastResponse.StatusCode, await pastResponse.Content.ReadAsStringAsync());
        using (var body = JsonDocument.Parse(await pastResponse.Content.ReadAsStringAsync()))
        {
            Assert.IsTrue(body.RootElement.GetProperty("errors").EnumerateArray()
                .Any(error => error.GetProperty("field").GetString() == "endDate"
                    && error.GetProperty("message").GetString()!.Contains("published end", StringComparison.Ordinal)));
        }

        // Cleared published dates still resolve the FixedValue window for the local-data gate.
        var cleared = SmaSettings();
        cleared.StartDate = null;
        cleared.EndDate = null;
        cleared.Symbols = new[] { "ZZZZ" };
        var clearedResponse = await host.PostAsync("/api/backtests", cleared);
        Assert.AreEqual(HttpStatusCode.BadRequest, clearedResponse.StatusCode, await clearedResponse.Content.ReadAsStringAsync());
        using (var body = JsonDocument.Parse(await clearedResponse.Content.ReadAsStringAsync()))
        {
            Assert.IsTrue(body.RootElement.GetProperty("errors").EnumerateArray()
                .Any(error => error.GetProperty("field").GetString() == "symbols"),
                "cleared dates on a published window must still hit the local-data gate");
        }
    }

    [Test]
    public async Task InvalidBaseKeyValuesAreRefusedWithNoRunAllocated()
    {
        var roots = BacktestTestSupport.NewScratch("form3-invalid");
        await using var host = await BacktestHostFixture.StartAsync(roots);
        var before = Directory.Exists(roots.Results)
            ? Directory.GetDirectories(roots.Results).Length
            : 0;

        var badMargin = SmaSettings();
        badMargin.MarginFactor = 51m;
        var marginResponse = await host.PostAsync("/api/backtests", badMargin);
        Assert.AreEqual(HttpStatusCode.BadRequest, marginResponse.StatusCode);
        using (var body = JsonDocument.Parse(await marginResponse.Content.ReadAsStringAsync()))
        {
            Assert.IsTrue(body.RootElement.GetProperty("errors").EnumerateArray()
                .Any(error => error.GetProperty("field").GetString() == "marginFactor"));
        }

        var badCash = SmaSettings();
        badCash.StartingCapital = 0m;
        var cashResponse = await host.PostAsync("/api/backtests", badCash);
        Assert.AreEqual(HttpStatusCode.BadRequest, cashResponse.StatusCode);

        var badDates = SmaSettings();
        badDates.StartDate = "2013-10-11";
        badDates.EndDate = "2013-10-07";
        var dateResponse = await host.PostAsync("/api/backtests", badDates);
        Assert.AreEqual(HttpStatusCode.BadRequest, dateResponse.StatusCode);

        var after = Directory.Exists(roots.Results)
            ? Directory.GetDirectories(roots.Results).Length
            : 0;
        Assert.AreEqual(before, after, "invalid requests must not allocate a run folder");
    }

    [Test]
    [Category("RealBacktest")]
    public async Task RealSmaCrossCashOverrideChangesStartingEquity()
    {
        var roots = BacktestTestSupport.NewScratch("form3-cash-real");
        await using var host = await BacktestHostFixture.StartAsync(roots, RealEngineOverrides());
        var settings = SmaSettings();
        settings.StartingCapital = 50000m;
        var response = await host.PostAsync("/api/backtests", settings);
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync());
        using var started = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var id = started.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 180);
        Assert.AreEqual(RunStatus.Completed, manifest.Status,
            $"code: {manifest.FailureCode}; events: {string.Join(" | ", manifest.Events.TakeLast(3).Select(item => item.Code))}");

        using var view = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs/" + id));
        Assert.AreEqual("50000", view.RootElement.GetProperty("passedParameters").GetProperty("wl-cash").GetString());
        Assert.AreEqual("50000", view.RootElement.GetProperty("effective").GetProperty("cash").GetString(),
            "effective cash must come from the result after a wl-cash override");

        using var config = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(roots.Results, id, "config", "lean.json")));
        Assert.AreEqual("50000", config.RootElement.GetProperty("parameters").GetProperty("wl-cash").GetString());
    }

    [Test]
    [Category("RealBacktest")]
    public async Task RealSmaCrossMarginOverrideWithinRangeIsApplied()
    {
        var roots = BacktestTestSupport.NewScratch("form3-margin-real");
        await using var host = await BacktestHostFixture.StartAsync(roots, RealEngineOverrides());
        var settings = SmaSettings();
        settings.MarginFactor = 2m;
        var response = await host.PostAsync("/api/backtests", settings);
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync());
        using var started = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var id = started.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 180);
        // P5-G fails the run when Security.Leverage does not match wl-margin-factor.
        Assert.AreEqual(RunStatus.Completed, manifest.Status,
            $"code: {manifest.FailureCode}; events: {string.Join(" | ", manifest.Events.TakeLast(3).Select(item => item.Code))}");

        using var view = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs/" + id));
        Assert.AreEqual("2", view.RootElement.GetProperty("passedParameters").GetProperty("wl-margin-factor").GetString());
        using var config = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(roots.Results, id, "config", "lean.json")));
        Assert.AreEqual("2", config.RootElement.GetProperty("parameters").GetProperty("wl-margin-factor").GetString());
    }

    [Test]
    [Category("RealBacktest")]
    public async Task RealNoPublishedSettingsStrategyStartsWithEngineDefaults()
    {
        var roots = BacktestTestSupport.NewScratch("form3-defaults-real");
        await using var host = await BacktestHostFixture.StartAsync(roots, RealEngineOverrides());
        var settings = new BacktestSettings
        {
            Strategy = NoPublished,
            Dataset = "local-lean"
        };
        var response = await host.PostAsync("/api/backtests", settings);
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync());
        using var started = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var id = started.RootElement.GetProperty("id").GetString()!;
        var manifest = await BacktestTestSupport.WaitForTerminal(host, id, 180);
        Assert.AreEqual(RunStatus.Completed, manifest.Status,
            $"code: {manifest.FailureCode}; events: {string.Join(" | ", manifest.Events.TakeLast(3).Select(item => item.Code))}");

        using var view = JsonDocument.Parse(await host.Client.GetStringAsync("/api/runs/" + id));
        Assert.IsFalse(view.RootElement.GetProperty("passedParameters").EnumerateObject().Any(),
            "defaults run must not pass wl-* overrides");
        Assert.AreEqual("100000", view.RootElement.GetProperty("effective").GetProperty("cash").GetString(),
            "run view must show the cash the engine actually used");
        Assert.AreEqual(JsonValueKind.Null, view.RootElement.GetProperty("startingCapital").ValueKind);
    }
}
