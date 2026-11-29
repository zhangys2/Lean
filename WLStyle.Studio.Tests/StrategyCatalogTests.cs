using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;
using CollectionAssert = NUnit.Framework.Legacy.CollectionAssert;

namespace QuantConnect.WLStyle.Studio.Tests;

[TestFixture]
public class StrategyCatalogTests
{
    [Test]
    public void CatalogEnumeratesOnlyWlStyleStrategiesFromTheConfiguredBuild()
    {
        var roots = BacktestTestSupport.NewScratch("catalog");
        var resolver = new Security.RootedPathResolver(roots.Paths);
        var catalog = new StrategyCatalog(roots.Paths, resolver, BacktestTestSupport.FixtureOptions());

        var names = catalog.List().Select(strategy => strategy.TypeName).ToArray();
        CollectionAssert.Contains(names, BacktestTestSupport.Strategy);
        CollectionAssert.Contains(names, BacktestTestSupport.ParityStrategy);
        Assert.IsFalse(names.Any(name => name.Contains("BasicTemplate", StringComparison.Ordinal)),
            "non-WLStyle algorithms must not be listed");
        Assert.IsNull(catalog.Find("Some.Arb.Dll"));

        var types = StrategyCatalog.ReadStrategyTypeNames(Path.Combine(
            roots.Lean, "fixtures", "QuantConnect.Algorithm.CSharp.dll"));
        CollectionAssert.IsNotEmpty(types);
        CollectionAssert.IsEmpty(StrategyCatalog.ReadStrategyTypeNames(Path.Combine(roots.Lean, "missing.dll")));
    }

    [Test]
    public void ValidExportShowsRangesInvalidExportShowsDeclaredDefaultOnly()
    {
        var roots = BacktestTestSupport.NewScratch("metadata");
        var resolver = new Security.RootedPathResolver(roots.Paths);
        var catalog = new StrategyCatalog(roots.Paths, resolver, BacktestTestSupport.FixtureOptions());

        var parity = catalog.Find(BacktestTestSupport.ParityStrategy);
        Assert.NotNull(parity);
        Assert.AreEqual(StrategyCatalog.MetadataAvailable, parity!.MetadataAvailability);
        var lookback = parity.Parameters.First(parameter => parameter.Name == "lookback");
        Assert.AreEqual(10m, lookback.Min);
        Assert.AreEqual(40m, lookback.Max);
        Assert.AreEqual(10m, lookback.Step);
        Assert.AreEqual(StrategyCatalog.MetadataAvailable, lookback.Availability);
        Assert.AreEqual("20", lookback.DefaultValue);

        var sma = catalog.Find("QuantConnect.Algorithm.CSharp.WLStyle.SmaCrossWLStyle");
        Assert.NotNull(sma);
        Assert.AreEqual(StrategyCatalog.MetadataUnavailable, sma!.MetadataAvailability);
        var fast = sma.Parameters.First(parameter => parameter.Name == "Fast");
        Assert.AreEqual("10", fast.DefaultValue);
        Assert.IsNull(fast.Min);
        Assert.AreEqual(StrategyCatalog.MetadataUnavailable, fast.Availability);

        var scoreCard = catalog.Find(BacktestTestSupport.Strategy);
        Assert.NotNull(scoreCard);
        Assert.AreEqual(StrategyCatalog.MetadataUnavailable, scoreCard!.MetadataAvailability);
        Assert.IsEmpty(scoreCard.Parameters);
    }
}
