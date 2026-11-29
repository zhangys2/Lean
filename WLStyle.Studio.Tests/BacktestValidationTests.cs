using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;
using QuantConnect.WLStyle.Studio.Security;
using CollectionAssert = NUnit.Framework.Legacy.CollectionAssert;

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
            MarginFactor = 5m,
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

        settings.Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["lookback"] = "20.5" };
        errors = Validate(catalog, resolver, settings);
        Assert.IsTrue(errors.Any(error => error.Message.Contains("integer", StringComparison.Ordinal)));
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
}
