using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Tests;

[TestFixture]
public class BacktestValidationTests
{
    private static (StrategyCatalog Catalog, RootedPathResolver Resolver) Build()
    {
        var roots = BacktestTestSupport.NewScratch("validation");
        var resolver = new RootedPathResolver(roots.Paths);
        return (new StrategyCatalog(roots.Paths, resolver, BacktestTestSupport.FixtureOptions()), resolver);
    }

    private static IReadOnlyList<ValidationError> Validate(
        StrategyCatalog catalog, RootedPathResolver resolver, BacktestSettings settings) =>
        BacktestValidation.Validate(settings, catalog.Find(settings.Strategy), resolver);

    [Test]
    public void ValidLocalSettingsPass()
    {
        var (catalog, resolver) = Build();
        var errors = Validate(catalog, resolver, BacktestTestSupport.Settings());
        Assert.IsEmpty(errors, string.Join("; ", errors.Select(error => error.Field + ": " + error.Message)));
    }

    [Test]
    public void UnsupportedOptionsAreRejectedWithAFieldError()
    {
        var (catalog, resolver) = Build();
        var settings = new BacktestSettings
        {
            Strategy = BacktestTestSupport.Strategy,
            Dataset = "custom-cloud",
            Symbols = new[] { "ZZZZ" },
            Resolution = "Weekly",
            StartDate = "not-a-date",
            EndDate = "2013-01-01",
            StartingCapital = -1m,
            MarginFactor = 51m,
            Sizer = "UnknownSizer",
            CommissionPerShare = -2m,
            SlippagePercent = 50m
        };
        var errors = Validate(catalog, resolver, settings);
        var fields = errors.Select(error => error.Field).ToHashSet(StringComparer.Ordinal);
        foreach (var field in new[]
                 {
                     "dataset", "symbols", "resolution", "startDate",
                     "startingCapital", "marginFactor", "sizer", "commissionPerShare", "slippagePercent"
                 })
        {
            CollectionAssert.Contains(fields, field);
        }
    }

    [Test]
    public void TraversalAndOutOfRootSymbolsNeverReachTheResolver()
    {
        var (catalog, resolver) = Build();
        var settings = BacktestTestSupport.Settings();
        settings.Symbols = new[] { "../etc/passwd" };
        var errors = Validate(catalog, resolver, settings);
        CollectionAssert.Contains(errors.Select(error => error.Field).ToArray(), "symbols");
    }

    [Test]
    public void ParameterRangesAreCheckedWithExactNamesAndEngineTypes()
    {
        var (catalog, resolver) = Build();
        var settings = BacktestTestSupport.Settings(BacktestTestSupport.ParityStrategy);
        settings.Symbols = new[] { "SPY", "QQQ", "IWM" };
        settings.Resolution = "Daily";
        settings.StartDate = "2010-01-01";
        settings.EndDate = "2020-12-31";
        settings.Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["lookback"] = "20" };
        Assert.IsEmpty(Validate(catalog, resolver, settings),
            string.Join("; ", Validate(catalog, resolver, settings).Select(error => error.Message)));

        settings.Parameters["lookback"] = "99";
        var errors = Validate(catalog, resolver, settings);
        Assert.IsTrue(errors.Any(error => error.Field == "parameters" && error.Message.Contains("between", StringComparison.Ordinal)));

        settings.Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["Lookback"] = "20" };
        errors = Validate(catalog, resolver, settings);
        Assert.IsTrue(errors.Any(error => error.Message.Contains("Unknown parameter", StringComparison.Ordinal)),
            "case-mismatched parameter names must be rejected");

        settings.Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["lookback"] = "not-a-number" };
        errors = Validate(catalog, resolver, settings);
        Assert.IsTrue(errors.Any(error => error.Field == "parameters"),
            "non-numeric text must fail the engine decimal parser");
    }

    [TestCase("bad symbol", new[] { "bad symbol" }, new string[0])]
    [TestCase("unknown indicator", new[] { "SPY" }, new[] { "STOCH" })]
    [TestCase("too many symbols", new[] { "SPY", "QQQ", "IWM", "DIA", "AAPL", "MSFT", "NVDA", "TSLA", "AMZN" }, new string[0])]
    public void ChartCaptureRejectsEngineInvalidInput(string _, string[] symbols, string[] indicators)
    {
        var (catalog, resolver) = Build();
        var settings = BacktestTestSupport.Settings();
        settings.CaptureCharts = new ChartCaptureSettings { Enabled = true, Symbols = symbols, Indicators = indicators };
        Assert.IsTrue(Validate(catalog, resolver, settings).Any(error => error.Field.StartsWith("captureCharts", StringComparison.Ordinal)));
    }

    [Test]
    public void ChartCaptureRequiresCatalogVerifiedStrategy()
    {
        var (catalog, resolver) = Build();
        var settings = BacktestTestSupport.Settings();
        settings.Strategy = "System.String";
        settings.CaptureCharts = new ChartCaptureSettings { Enabled = true, Symbols = new[] { "SPY" } };
        var errors = BacktestValidation.Validate(settings, null, resolver);
        Assert.IsTrue(errors.Any(error => error.Field == "captureCharts"));
    }

    [Test]
    public void ChartCaptureAddsOnlyChartKeysWhenEnabledAndLeavesOffParametersUnchanged()
    {
        var (catalog, _) = Build();
        var settings = BacktestTestSupport.Settings();
        var descriptor = catalog.Find(settings.Strategy);
        var baseline = BacktestValidation.PassedParameters(settings, descriptor);
        settings.CaptureCharts = new ChartCaptureSettings { Enabled = false };
        CollectionAssert.AreEquivalent(baseline, BacktestValidation.PassedParameters(settings, descriptor));
        settings.CaptureCharts = new ChartCaptureSettings
        {
            Enabled = true, Symbols = new[] { "SPY" }, Indicators = new[] { "SMA", "RSI" }
        };
        var passed = BacktestValidation.PassedParameters(settings, descriptor);
        Assert.AreEqual("true", passed["wl-charts"]);
        Assert.AreEqual("SPY", passed["wl-charts-symbols"]);
        Assert.AreEqual("SMA,RSI", passed["wl-charts-indicators"]);
    }

    /// <summary>
    /// Chart capture checks symbols the way the run does: trimmed and upper-cased first, so a
    /// lower-case ticker the run trades (spy) is captured as SPY. The normalized form is stored
    /// back on the request, recorded in the manifest and sent to the engine, whose chart parser
    /// expects uppercase tickers. What normalization still refuses (an underscore) keeps the
    /// captureCharts field error, and symbols that collide only after normalization are duplicates.
    /// </summary>
    [Test]
    public void ChartCaptureNormalizesSymbolsBeforeCheckingThem()
    {
        var (catalog, resolver) = Build();
        var settings = BacktestTestSupport.Settings();
        settings.CaptureCharts = new ChartCaptureSettings
        {
            Enabled = true, Symbols = new[] { "spy", " qqq " }, Indicators = new[] { "SMA" }
        };
        var errors = Validate(catalog, resolver, settings);
        Assert.IsFalse(errors.Any(error => error.Field.StartsWith("captureCharts", StringComparison.Ordinal)),
            "lower-case and padded tickers are normalized, not refused: "
            + string.Join("; ", errors.Select(error => error.Message)));
        CollectionAssert.AreEqual(new[] { "SPY", "QQQ" }, settings.CaptureCharts.Symbols,
            "the normalized form is stored back on the request");

        var passed = BacktestValidation.PassedParameters(settings, catalog.Find(settings.Strategy));
        Assert.AreEqual("SPY,QQQ", passed["wl-charts-symbols"],
            "the engine receives the normalized tickers its chart parser accepts");

        // What normalization still refuses keeps the field error.
        settings.CaptureCharts = new ChartCaptureSettings
        {
            Enabled = true, Symbols = new[] { "SPY_EXTRA" }, Indicators = new string[0]
        };
        Assert.IsTrue(Validate(catalog, resolver, settings)
            .Any(error => error.Field == "captureCharts.symbols"),
            "an underscore the engine's ticker grammar refuses is still refused");

        // Symbols that collide only after normalization are duplicates.
        settings.CaptureCharts = new ChartCaptureSettings
        {
            Enabled = true, Symbols = new[] { "spy", "SPY" }, Indicators = new string[0]
        };
        var duplicateErrors = Validate(catalog, resolver, settings);
        Assert.IsTrue(duplicateErrors.Any(error => error.Field == "captureCharts.symbols"
                && error.Message.Contains("Duplicate", StringComparison.Ordinal)),
            "spy and SPY are the same symbol once normalized: "
            + string.Join("; ", duplicateErrors.Select(error => error.Message)));
    }

    [Test]
    public void UnknownJsonPropertiesAreRejected()
    {
        var (catalog, resolver) = Build();
        var settings = BacktestTestSupport.Settings();
        settings.Unknown["stratgy"] = System.Text.Json.JsonDocument.Parse("1").RootElement;
        var errors = Validate(catalog, resolver, settings);
        Assert.IsTrue(errors.Any(error => error.Field == "stratgy" && error.Message == "Unrecognized setting."));
    }

    [Test]
    public void ScoreCardSwitchIsSentForWorkspaceRunsOnlyAndReservedAgainstUserParameters()
    {
        var (catalog, resolver) = Build();
        var settings = BacktestTestSupport.Settings();
        var descriptor = catalog.Find(settings.Strategy);

        // Built-in runs stay exactly as they are: no switch.
        var builtIn = BacktestValidation.PassedParameters(settings, descriptor);
        Assert.IsFalse(builtIn.ContainsKey(SettingKeys.ScoreCard),
            "a built-in run does not send the scorecard switch");

        // Every workspace run carries it.
        var workspace = BacktestValidation.PassedParameters(settings, descriptor, workspaceRun: true);
        Assert.AreEqual("true", workspace[SettingKeys.ScoreCard],
            "a workspace run sends the scorecard switch");

        // A request's own parameters can never set the reserved key, in either letter case.
        foreach (var name in new[] { "wl-scorecard", "WL-ScoreCard" })
        {
            settings.Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { [name] = "false" };
            var errors = Validate(catalog, resolver, settings);
            Assert.IsTrue(errors.Any(error => error.Field == "parameters"
                    && error.Message.Contains("reserved", StringComparison.Ordinal)),
                $"'{name}' is refused as reserved: {string.Join("; ", errors.Select(e => e.Message))}");
        }
    }
}
