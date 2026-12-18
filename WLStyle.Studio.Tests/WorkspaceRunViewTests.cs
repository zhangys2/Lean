using NUnit.Framework;
using QuantConnect.WLStyle.Studio.Backtests;
using WLStyle.Studio.Editor;

namespace QuantConnect.WLStyle.Studio.Tests;

/// <summary>
/// RunView projection of workspace runs: a manifest whose workspaceSource record is present but
/// invalid must not fall back to the built-in catalog entry of the same name (its identity and
/// settings show unavailable), and a valid workspace run shows wl-symbols in passedParameters
/// with the same shape checks as SafeSymbols.
/// </summary>
[TestFixture]
public class WorkspaceRunViewTests
{
    private const string CollidingType = "QuantConnect.Algorithm.CSharp.WLStyle.StudioSmaCrossWLStyle";

    private static ProjectionContext ContextWithBuiltIn()
    {
        var descriptor = new StrategyDescriptor(
            CollidingType, "StudioSmaCrossWLStyle",
            new[]
            {
                new ParameterDescriptor("Fast", "int", "10", 5m, 15m, 1m,
                    StrategyCatalog.MetadataAvailable, null, true)
            },
            true,
            new[]
            {
                new SettingCapability(SettingKeys.Symbols, true, "spy", StrategyCatalog.FixedByStrategy),
                new SettingCapability(SettingKeys.Start, true, "2013-10-07", StrategyCatalog.FixedByStrategy),
                new SettingCapability(SettingKeys.End, true, "2013-10-11", StrategyCatalog.FixedByStrategy)
            },
            StrategyCatalog.MetadataAvailable, null, true, null,
            "sha256:" + new string('a', 64), 1, null, "sha256:" + new string('b', 64));
        return new ProjectionContext(
            new Dictionary<string, StrategyDescriptor>(StringComparer.Ordinal) { [CollidingType] = descriptor },
            "QuantConnect.Algorithm.CSharp.dll");
    }

    private static WorkspaceSourceRecord ValidRecord() => new(
        "Collision.cs",
        new string('d', 64),
        new Dictionary<string, string>(StringComparer.Ordinal) { ["Collision.cs"] = new string('e', 64) });

    private static RunManifest WorkspaceManifest(WorkspaceSourceRecord record) => new()
    {
        SchemaVersion = RunStore.CurrentSchema,
        Id = "run-workspace-1",
        Status = RunStatus.Completed,
        Phase = RunStatus.Completed,
        Strategy = CollidingType,
        BuiltType = CollidingType,
        Dataset = BacktestValidation.LocalDataset,
        Symbols = new[] { "QQQ" },
        Resolution = "Daily",
        StartDate = "2020-01-02",
        EndDate = "2020-06-01",
        BuildAssembly = WorkspaceBuildIdentity.AssemblyName,
        LaunchedAssembly = "build/" + WorkspaceBuildIdentity.AssemblyFileName,
        BuildDigest = "sha256:" + new string('c', 64),
        SourceRevision = record?.AggregateHash ?? "unavailable",
        WorkspaceSource = record,
        PassedProvenance = SettingKeys.PassedProvenance,
        PassedParameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [SettingKeys.Symbols] = "QQQ",
            [SettingKeys.Start] = "2020-01-02"
        },
        Requested = new RequestedSettings(
            new[] { "QQQ" }, "Daily", "2020-01-02", "2020-06-01", "100000", "1", "Quantity", "",
            "0", "0", new Dictionary<string, string>()),
        Effective = new EffectiveSettings(
            "QQQ", "Daily", "2020-01-02", "2020-06-01", "100000", "1", "Quantity", "0", "0",
            "result", "QQQ", EffectiveSettings.TradedSymbolsProvenance)
    };

    [Test]
    public void InvalidWorkspaceRecordNeverFallsBackToTheBuiltInOfTheSameName()
    {
        // Present but invalid: the aggregate hash is not a 64-hex hash.
        var record = new WorkspaceSourceRecord(
            "Collision.cs",
            "not-a-hash",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["Collision.cs"] = new string('e', 64) });
        var view = RunView.From(WorkspaceManifest(record), "run-workspace-1", ContextWithBuiltIn(), false);

        Assert.AreEqual(RunView.Unavailable, view.Strategy,
            "an invalid record must not be described through the built-in catalog entry");
        Assert.AreEqual(RunView.Unavailable, view.BuiltType);
        Assert.IsEmpty(view.Symbols);
        Assert.IsEmpty(view.Parameters);
        Assert.IsEmpty(view.PassedParameters);
        Assert.IsEmpty(view.Requested.Symbols);
        Assert.AreEqual(EffectiveSettings.UnknownValue, view.Effective.Symbols);
        Assert.AreEqual(RunView.Unavailable, view.SourceRevision);
        Assert.AreEqual(RunView.Unavailable, view.BuildAssembly);
        Assert.AreEqual(RunView.Unavailable, view.LaunchedAssembly);
    }

    [Test]
    public void ValidWorkspaceRecordShowsWlSymbolsInPassedParameters()
    {
        var view = RunView.From(WorkspaceManifest(ValidRecord()), "run-workspace-1", ContextWithBuiltIn(), false);

        Assert.AreEqual(CollidingType, view.Strategy);
        Assert.AreEqual(new[] { "QQQ" }, view.Symbols);
        Assert.IsTrue(view.PassedParameters.TryGetValue(SettingKeys.Symbols, out var symbols),
            "wl-symbols is shown for a workspace run");
        Assert.AreEqual("QQQ", symbols);
        Assert.IsTrue(view.PassedParameters.TryGetValue(SettingKeys.Start, out var start));
        Assert.AreEqual("2020-01-02", start);
    }

    [Test]
    public void WorkspaceWlSymbolsKeepsTheSafeSymbolsShapeChecks()
    {
        var manifest = WorkspaceManifest(ValidRecord());
        manifest.PassedParameters[SettingKeys.Symbols] = "QQQ,not a symbol!";
        var view = RunView.From(manifest, "run-workspace-1", ContextWithBuiltIn(), false);
        Assert.IsFalse(view.PassedParameters.ContainsKey(SettingKeys.Symbols),
            "a symbol that fails the shape check drops the whole wl-symbols value");
        Assert.IsTrue(view.PassedParameters.ContainsKey(SettingKeys.Start),
            "other passed keys are unaffected");

        manifest.PassedParameters[SettingKeys.Symbols] = "qqq";
        view = RunView.From(manifest, "run-workspace-1", ContextWithBuiltIn(), false);
        Assert.AreEqual("QQQ", view.PassedParameters[SettingKeys.Symbols],
            "shape-valid symbols are projected canonically uppercased");

        manifest.PassedParameters[SettingKeys.Symbols] =
            string.Join(",", Enumerable.Range(0, 21).Select(i => "S" + i));
        view = RunView.From(manifest, "run-workspace-1", ContextWithBuiltIn(), false);
        Assert.IsFalse(view.PassedParameters.ContainsKey(SettingKeys.Symbols),
            "more than 20 symbols exceeds the SafeSymbols bound");
    }

    [Test]
    public void BuiltInRunStillBindsWlSymbolsToTheCatalogUniverse()
    {
        var manifest = WorkspaceManifest(null);
        manifest.PassedParameters[SettingKeys.Symbols] = "SPY";
        var view = RunView.From(manifest, "run-workspace-1", ContextWithBuiltIn(), false);
        Assert.AreEqual("SPY", view.PassedParameters[SettingKeys.Symbols],
            "the built-in universe still admits its own symbol");

        manifest.PassedParameters[SettingKeys.Symbols] = "QQQ";
        view = RunView.From(manifest, "run-workspace-1", ContextWithBuiltIn(), false);
        Assert.IsFalse(view.PassedParameters.ContainsKey(SettingKeys.Symbols),
            "a symbol outside the built-in universe is still not shown");
        Assert.AreEqual(CollidingType, view.Strategy,
            "a manifest without a workspace record keeps the catalog projection");
    }
}
