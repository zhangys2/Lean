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

    [Test]
    public void DescribeFromBytesUsesNoNameKeyedTablesWhileListKeepsThem()
    {
        var roots = BacktestTestSupport.NewScratch("catalog-bytes-tables");
        var resolver = new Security.RootedPathResolver(roots.Paths);
        var catalog = new StrategyCatalog(roots.Paths, resolver, BacktestTestSupport.FixtureOptions());
        var bytes = File.ReadAllBytes(Path.Combine(roots.Lean, "fixtures", "QuantConnect.Algorithm.CSharp.dll"));
        const string typeName = "QuantConnect.Algorithm.CSharp.WLStyle.WLParityDemo";

        // The built-in catalog entry keeps its published, name-keyed settings.
        var builtIn = catalog.Find(typeName);
        Assert.NotNull(builtIn, "the fixture build must contain the built-in strategy");
        Assert.AreEqual("2010-01-01",
            builtIn!.Capabilities.First(capability => capability.Key == SettingKeys.Start).FixedValue);
        Assert.AreEqual("iwm,qqq,spy",
            builtIn.Capabilities.First(capability => capability.Key == SettingKeys.Symbols).FixedValue);
        Assert.AreEqual(1m, builtIn.StandaloneMarginFactor);
        Assert.IsNotEmpty(builtIn.Parameters);

        // The same type described from bytes (a workspace build) uses none of the name-keyed
        // tables: no fixed settings, no standalone margin, no declared defaults or sidecar.
        var workspace = catalog.DescribeFromBytes(bytes, typeName);
        Assert.NotNull(workspace);
        foreach (var capability in workspace!.Capabilities)
        {
            Assert.IsNull(capability.FixedValue,
                $"{capability.Key} must not inherit the built-in's published value");
        }
        Assert.IsNull(workspace.StandaloneMarginFactor);
        Assert.IsEmpty(workspace.Parameters);
        // Facts from the bytes and the engine contract still apply.
        Assert.AreEqual(StrategyCatalog.Digest(bytes), workspace.BuildDigest);
        Assert.IsTrue(workspace.Runnable);
        Assert.IsTrue(workspace.Capabilities.First(capability => capability.Key == SettingKeys.Cash).Applicable,
            "base keys stay applicable under the engine contract");
    }
}
