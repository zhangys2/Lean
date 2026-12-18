using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;

namespace QuantConnect.WLStyle.Studio.Tests;

[TestFixture]
public class StrategyCatalogBytesTests
{
    [Test]
    public void DescribeFromBytesAppliesTheSameRulesToGivenBytes()
    {
        var roots = BacktestTestSupport.NewScratch("catalog-bytes");
        var resolver = new Security.RootedPathResolver(roots.Paths);
        var catalog = new StrategyCatalog(roots.Paths, resolver, BacktestTestSupport.FixtureOptions());
        var bytes = File.ReadAllBytes(Path.Combine(roots.Lean, "fixtures", "QuantConnect.Algorithm.CSharp.dll"));

        var sma = catalog.DescribeFromBytes(bytes, "QuantConnect.Algorithm.CSharp.WLStyle.SmaCrossWLStyle");
        Assert.NotNull(sma);
        Assert.AreEqual(StrategyCatalog.Digest(bytes), sma!.BuildDigest);
        Assert.IsTrue(sma.Runnable);
        Assert.IsTrue(sma.Capabilities.First(capability => capability.Key == SettingKeys.Cash).Applicable,
            "base keys are applicable under the engine contract");

        // Opt-in keys come from the attribute in these exact bytes.
        var studio = catalog.DescribeFromBytes(bytes, "QuantConnect.Algorithm.CSharp.WLStyle.StudioSmaCrossWLStyle");
        Assert.NotNull(studio);
        Assert.IsTrue(studio!.Capabilities.First(capability => capability.Key == SettingKeys.Symbols).Applicable);
        Assert.AreEqual(StrategyCatalog.Digest(bytes), studio.BuildDigest);

        // Fail closed: unknown type, invalid bytes, missing name.
        Assert.IsNull(catalog.DescribeFromBytes(bytes, "QuantConnect.Algorithm.CSharp.WLStyle.NoSuchType"));
        Assert.IsNull(catalog.DescribeFromBytes(new byte[] { 1, 2, 3 }, "Anything.At.All"));
        Assert.IsNull(catalog.DescribeFromBytes(bytes, null));
        Assert.IsNull(catalog.DescribeFromBytes(null, "QuantConnect.Algorithm.CSharp.WLStyle.SmaCrossWLStyle"));
    }
}
