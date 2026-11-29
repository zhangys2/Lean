using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;
using CollectionAssert = NUnit.Framework.Legacy.CollectionAssert;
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

    [Test]
    public void ValidLocalSettingsPass()
    {
        var (catalog, resolver) = Build();
        var errors = BacktestValidation.Validate(BacktestTestSupport.Settings(), catalog, resolver);
        Assert.IsEmpty(errors, string.Join("; ", errors.Select(error => error.Field + ": " + error.Message)));
    }

    [Test]
    public void UnsupportedOptionsAreRejectedWithAFieldError()
    {
        var (catalog, resolver) = Build();
        var settings = new BacktestSettings
        {
            Strategy = "arbitrary.dll",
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
        var errors = BacktestValidation.Validate(settings, catalog, resolver);
        var fields = errors.Select(error => error.Field).ToHashSet(StringComparer.Ordinal);
        foreach (var field in new[]
                 {
                     "strategy", "dataset", "symbols", "resolution", "startDate",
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
        var errors = BacktestValidation.Validate(settings, catalog, resolver);
        CollectionAssert.Contains(errors.Select(error => error.Field).ToArray(), "symbols");
        Assert.IsTrue(errors.Any(error => error.Message.Contains("Invalid symbol", StringComparison.Ordinal)));
    }

    [Test]
    public void ParameterRangesAreCheckedOnlyWhenMetadataIsValid()
    {
        var (catalog, resolver) = Build();
        var settings = BacktestTestSupport.Settings(BacktestTestSupport.ParityStrategy);
        settings.Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["lookback"] = "20" };
        Assert.IsEmpty(BacktestValidation.Validate(settings, catalog, resolver));

        settings.Parameters["lookback"] = "99";
        var errors = BacktestValidation.Validate(settings, catalog, resolver);
        Assert.IsTrue(errors.Any(error => error.Field == "parameters"
                                          && error.Message.Contains("must be between", StringComparison.Ordinal)),
            string.Join("; ", errors.Select(error => error.Message)));

        settings.Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["unsupported"] = "1" };
        errors = BacktestValidation.Validate(settings, catalog, resolver);
        Assert.IsTrue(errors.Any(error => error.Message.Contains("Unknown parameter", StringComparison.Ordinal)));
    }
}
