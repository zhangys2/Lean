using NUnit.Framework;
using WLStyle.Studio.Editor;

namespace WLStyle.Studio.Tests.Editor;

/// <summary>
/// The remembered-settings store: missing file gives empty settings, writes are revision-checked
/// and keep a stable id, corrupt files are reported and never overwritten silently, unknown fields
/// and wrong shapes are refused, and links are refused.
/// </summary>
[TestFixture]
public class StudioSettingsStoreTests
{
    private static StudioSettingsStore NewStore(WorkspaceHarness harness) => new(harness.Workspace);

    [Test]
    public void MissingFileGivesEmptySettingsAndEmptyRevision()
    {
        using var harness = new WorkspaceHarness();
        var store = NewStore(harness);

        var snapshot = store.Read("AlphaOne.cs");

        Assert.That(snapshot.Exists, Is.False);
        Assert.That(snapshot.Corrupt, Is.False);
        Assert.That(snapshot.Id, Is.Null);
        Assert.That(snapshot.Revision, Is.EqualTo(SourceHash.Compute(Array.Empty<byte>())));
        Assert.That(snapshot.Settings.Symbols, Is.Empty);
    }

    [Test]
    public void WriteCreatesIdAndReadRoundTrips()
    {
        using var harness = new WorkspaceHarness();
        var store = NewStore(harness);
        var missing = store.Read("AlphaOne.cs");

        var written = store.Write("AlphaOne.cs", missing.Revision, new StrategySettingsData
        {
            Symbols = new[] { "SPY" },
            Resolution = "Minute",
            StartDate = "2013-10-07",
            StartingCapital = 100000m,
            Parameters = new Dictionary<string, string> { ["Fast"] = "8" }
        });

        Assert.That(written.Id, Is.Not.Null);
        Assert.That(StudioSettingsStore.IdPattern.IsMatch(written.Id), Is.True);
        var read = store.Read("AlphaOne.cs");
        Assert.That(read.Exists, Is.True);
        Assert.That(read.Corrupt, Is.False);
        Assert.That(read.Id, Is.EqualTo(written.Id));
        Assert.That(read.Revision, Is.EqualTo(written.Revision));
        Assert.That(read.Settings.Symbols, Is.EqualTo(new[] { "SPY" }));
        Assert.That(read.Settings.Parameters["Fast"], Is.EqualTo("8"));
        Assert.That(read.Settings.StartingCapital, Is.EqualTo(100000m));
        // The file lives under .studio and never appears in the source listing.
        Assert.That(File.Exists(Path.Combine(harness.WorkspaceRoot, ".studio", "strategies", "AlphaOne.cs.json")), Is.True);
        Assert.That(harness.Workspace.ListFiles(), Is.EqualTo(new[] { "AlphaOne.cs" }));
    }

    [Test]
    public void IdIsStableAcrossWrites()
    {
        using var harness = new WorkspaceHarness();
        var store = NewStore(harness);
        var first = store.Write("AlphaOne.cs", store.Read("AlphaOne.cs").Revision, new StrategySettingsData());
        var second = store.Write("AlphaOne.cs", first.Revision, new StrategySettingsData { Sizer = "Quantity" });

        Assert.That(second.Id, Is.EqualTo(first.Id));
        Assert.That(second.Revision, Is.Not.EqualTo(first.Revision));
    }

    [Test]
    public void StaleBaseRevisionConflictsWithCurrentRevision()
    {
        using var harness = new WorkspaceHarness();
        var store = NewStore(harness);
        var first = store.Write("AlphaOne.cs", store.Read("AlphaOne.cs").Revision, new StrategySettingsData());

        var conflict = Assert.Throws<SettingsConflictException>(() =>
            store.Write("AlphaOne.cs", "deadbeef", new StrategySettingsData()));

        Assert.That(conflict.CurrentRevision, Is.EqualTo(first.Revision));
        // Nothing was overwritten.
        Assert.That(store.Read("AlphaOne.cs").Revision, Is.EqualTo(first.Revision));
    }

    [Test]
    public void CorruptFileIsReportedAndOnlyExplicitlyOverwritten()
    {
        using var harness = new WorkspaceHarness();
        var store = NewStore(harness);
        var path = Path.Combine(harness.WorkspaceRoot, ".studio", "strategies", "AlphaOne.cs.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "this is not json");

        var corrupt = store.Read("AlphaOne.cs");
        Assert.That(corrupt.Exists, Is.True);
        Assert.That(corrupt.Corrupt, Is.True);
        Assert.That(corrupt.Id, Is.Null);

        // A mismatched revision is refused; the corrupt bytes stay untouched.
        Assert.Throws<SettingsConflictException>(() =>
            store.Write("AlphaOne.cs", "deadbeef", new StrategySettingsData()));
        Assert.That(File.ReadAllText(path), Is.EqualTo("this is not json"));

        // Basing the PUT on the corrupt file's own revision is an explicit overwrite.
        var written = store.Write("AlphaOne.cs", corrupt.Revision, new StrategySettingsData());
        Assert.That(written.Corrupt, Is.False);
        Assert.That(store.Read("AlphaOne.cs").Corrupt, Is.False);
    }

    [Test]
    public void UnknownFieldsAndBadShapesAreRefused()
    {
        using var harness = new WorkspaceHarness();
        var store = NewStore(harness);
        var revision = store.Read("AlphaOne.cs").Revision;

        var unknown = new StrategySettingsData();
        unknown.Unknown["extra"] = System.Text.Json.JsonDocument.Parse("1").RootElement;
        Assert.Throws<EditorValidationException>(() => store.Write("AlphaOne.cs", revision, unknown));

        Assert.Throws<EditorValidationException>(() => store.Write("AlphaOne.cs", revision,
            new StrategySettingsData { Symbols = new string[21] }));
        Assert.Throws<EditorValidationException>(() => store.Write("AlphaOne.cs", revision,
            new StrategySettingsData { Resolution = new string('x', 65) }));
        Assert.Throws<EditorValidationException>(() => store.Write("AlphaOne.cs", revision,
            new StrategySettingsData
            {
                Parameters = Enumerable.Range(0, 65)
                    .ToDictionary(i => "p" + i, i => "1")
            }));
        Assert.Throws<EditorValidationException>(() => store.Write("AlphaOne.cs", revision,
            new StrategySettingsData
            {
                Parameters = new Dictionary<string, string> { ["k"] = new string('v', 65) }
            }));
        // Nothing was written by the refused PUTs.
        Assert.That(store.Read("AlphaOne.cs").Exists, Is.False);
    }

    [Test]
    public void GetOrCreateIdCreatesOnFirstNeedAndLeavesCorruptAlone()
    {
        using var harness = new WorkspaceHarness();
        var store = NewStore(harness);

        var created = store.GetOrCreateId("AlphaOne.cs");
        Assert.That(created, Is.Not.Null);
        Assert.That(store.GetOrCreateId("AlphaOne.cs"), Is.EqualTo(created), "the id is stable");
        Assert.That(store.Read("AlphaOne.cs").Settings.Symbols, Is.Empty);

        var path = Path.Combine(harness.WorkspaceRoot, ".studio", "strategies", "AlphaOne.cs.json");
        File.WriteAllText(path, "garbage");
        Assert.That(store.GetOrCreateId("AlphaOne.cs"), Is.Null,
            "a corrupt file is never overwritten silently");
        Assert.That(File.ReadAllText(path), Is.EqualTo("garbage"));
    }

    [Test]
    public void GetOrCreateIdWithoutASourceCreatesNothing()
    {
        using var harness = new WorkspaceHarness();
        var store = NewStore(harness);

        // The source was renamed or deleted while the compile ran: no id, no settings file.
        Assert.That(store.GetOrCreateId("Missing.cs"), Is.Null);
        Assert.That(store.Read("Missing.cs").Exists, Is.False);
        Assert.That(File.Exists(Path.Combine(harness.WorkspaceRoot, ".studio", "strategies", "Missing.cs.json")),
            Is.False);
    }

    [Test]
    public void MoveLeftoverAsideMovesOnlyOrphanedSettingsWithoutLoss()
    {
        using var harness = new WorkspaceHarness();
        var store = NewStore(harness);

        // No settings at all: nothing to move.
        Assert.That(store.MoveLeftoverAside("AlphaOne.cs"), Is.False);

        // Live settings (the source exists) are not a leftover.
        var written = store.Write("AlphaOne.cs", store.Read("AlphaOne.cs").Revision,
            new StrategySettingsData { Symbols = new[] { "SPY" } });
        Assert.That(store.MoveLeftoverAside("AlphaOne.cs"), Is.False);
        Assert.That(store.Read("AlphaOne.cs").Id, Is.EqualTo(written.Id));

        // Orphaned settings (the source is gone) move aside, bytes and id intact.
        var settingsPath = Path.Combine(harness.WorkspaceRoot, ".studio", "strategies", "AlphaOne.cs.json");
        var bytes = File.ReadAllBytes(settingsPath);
        File.Delete(Path.Combine(harness.WorkspaceRoot, "AlphaOne.cs"));
        Assert.That(store.MoveLeftoverAside("AlphaOne.cs"), Is.True);

        Assert.That(File.Exists(settingsPath), Is.False);
        Assert.That(store.Read("AlphaOne.cs").Exists, Is.False, "the settings API no longer sees them");
        var aside = Directory.GetFiles(Path.Combine(harness.WorkspaceRoot, ".studio", "strategies"), ".leftover-*");
        Assert.That(aside, Has.Length.EqualTo(1));
        Assert.That(File.ReadAllBytes(aside[0]), Is.EqualTo(bytes), "the leftover is preserved without loss");
        // A second call finds nothing: the aside name is never read back.
        Assert.That(store.MoveLeftoverAside("AlphaOne.cs"), Is.False);
    }

    [Test]
    public void SymlinkedSettingsFileIsRefused()
    {
        using var harness = new WorkspaceHarness();
        var store = NewStore(harness);
        var outside = Path.Combine(harness.Scratch, "outside.json");
        File.WriteAllText(outside, "{}");
        var directory = Path.Combine(harness.WorkspaceRoot, ".studio", "strategies");
        Directory.CreateDirectory(directory);
        File.CreateSymbolicLink(Path.Combine(directory, "AlphaOne.cs.json"), outside);

        Assert.Throws<EditorPathException>(() => store.Read("AlphaOne.cs"));
    }

    [Test]
    public void DotSegmentStrategyPathsAreRefused()
    {
        using var harness = new WorkspaceHarness();
        var store = NewStore(harness);

        Assert.Throws<EditorPathException>(() => store.Read(".studio/x.cs"));
        Assert.Throws<EditorPathException>(() => store.Read("../escape.cs"));
        Assert.Throws<EditorPathException>(() => store.Read("sub/.hidden/x.cs"));
    }
}
