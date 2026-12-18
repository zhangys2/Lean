using NUnit.Framework;
using WLStyle.Studio.Editor;

namespace WLStyle.Studio.Tests.Editor;

/// <summary>
/// Strategy source editing and file lifecycle: class renaming through syntax tokens (with the
/// meaning-preserving refusals), template shape, no-replace creates (including concurrent ones),
/// rename keeping the settings id with every check before any move, delete to a recoverable
/// trash, restore checking both targets before moving either file, leftover settings never
/// inherited, and interrupted rename/delete losing neither file.
/// </summary>
[TestFixture]
public class WorkspaceStrategyFilesTests
{
    private sealed class Fixture : IDisposable
    {
        public Fixture()
        {
            Root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "tmp", "lean-p5", "pr2-strategy-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Options = new EditorWorkspaceOptions { RootPath = Root };
            Workspace = new StrategyWorkspace(Options);
            Settings = new StudioSettingsStore(Workspace);
            var buildRoot = Path.Combine(Path.GetDirectoryName(Root)!, "build-" + Guid.NewGuid().ToString("N"));
            Files = new WorkspaceStrategyFiles(Workspace, Settings,
                new CompileService(Workspace, new CompileOptions { DotnetPath = "dotnet", BuildRoot = buildRoot }),
                Options);
        }

        public string Root { get; }
        public EditorWorkspaceOptions Options { get; }
        public StrategyWorkspace Workspace { get; }
        public StudioSettingsStore Settings { get; }
        public WorkspaceStrategyFiles Files { get; }

        public string AddSource(string relativePath, string text)
        {
            var path = Path.Combine(Root, Path.Combine(relativePath.Split('/')));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }

        public string WriteSettings(string path, StrategySettingsData data)
        {
            var snapshot = Settings.Read(path);
            return Settings.Write(path, snapshot.Revision, data).Id!;
        }

        /// <summary>The on-disk settings file of one strategy path.</summary>
        public string SettingsFile(string path) =>
            Path.Combine(Root, ".studio", "strategies", Path.Combine(path.Split('/'))) + ".json";

        /// <summary>Creates a leftover: settings written while the source existed, source removed.</summary>
        public string MakeLeftover(string path, StrategySettingsData data)
        {
            AddSource(path, "public class Gone { }\n");
            var id = WriteSettings(path, data);
            File.Delete(Path.Combine(Root, Path.Combine(path.Split('/'))));
            return id;
        }

        /// <summary>The aside files left next to the settings (dot-names the API never reads).</summary>
        public string[] AsideFiles(string directory = "")
        {
            var full = Path.Combine(Root, ".studio", "strategies", directory);
            return Directory.Exists(full)
                ? Directory.GetFiles(full, ".leftover-*").Select(path => Path.GetFileName(path)!).ToArray()
                : Array.Empty<string>();
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    private const string StrategyText =
        "using QuantConnect.Algorithm.WLStyle;\n" +
        "namespace WorkspaceStrategies\n" +
        "{\n" +
        "    public sealed class OldStrategy : WLStrategyBase\n" +
        "    {\n" +
        "        public OldStrategy() { }\n" +
        "        public override void Initialize()\n" +
        "        {\n" +
        "            var fast = AddParameter(\"Fast\", 10, 5, 15, 1);\n" +
        "            var other = new OldStrategy();\n" +
        "        }\n" +
        "    }\n" +
        "}\n";

    [Test]
    public void RenameClassRenamesDeclarationConstructorsAndSelfReferences()
    {
        var renamed = StrategySourceEditor.RenameClass(StrategyText, "OldStrategy", "NewStrategy");

        Assert.That(renamed, Is.Not.Null);
        Assert.That(renamed!, Does.Contain("class NewStrategy"));
        Assert.That(renamed!, Does.Contain("public NewStrategy()"));
        Assert.That(renamed!, Does.Contain("new NewStrategy()"));
        Assert.That(renamed!, Does.Not.Contain("OldStrategy"));
        // Unrelated identifiers are untouched.
        Assert.That(renamed!, Does.Contain("AddParameter(\"Fast\", 10, 5, 15, 1)"));
    }

    [Test]
    public void RenameClassRenamesNamespaceQualifiedSelfReferencesButNotForeignDotReferences()
    {
        var text =
            "namespace WorkspaceStrategies\n" +
            "{\n" +
            "    public sealed class OldStrategy\n" +
            "    {\n" +
            "        public OldStrategy Make()\n" +
            "        {\n" +
            "            var a = new WorkspaceStrategies.OldStrategy();\n" +
            "            var b = new OtherNs.OldStrategy();\n" +
            "            return a;\n" +
            "        }\n" +
            "    }\n" +
            "}\n";
        var renamed = StrategySourceEditor.RenameClass(text, "OldStrategy", "NewStrategy", out var reason);

        Assert.That(renamed, Is.Not.Null, reason);
        // The class's own namespace on the left of the dot: renamed.
        Assert.That(renamed!, Does.Contain("new WorkspaceStrategies.NewStrategy()"));
        // A foreign left side binds to another declaration: left untouched, meaning preserved.
        Assert.That(renamed!, Does.Contain("new OtherNs.OldStrategy()"));
        Assert.That(renamed!, Does.Contain("class NewStrategy"));
    }

    [Test]
    public void RenameClassRefusesWhenTheOldNameIsDeclaredElsewhereOrTheNewNameIsUsed()
    {
        // Old name also declared as a member: renaming its uses would change meaning.
        var member =
            "public static class Labels\n" +
            "{\n" +
            "    public static int OldStrategy() => 1;\n" +
            "}\n" +
            "public sealed class OldStrategy\n" +
            "{\n" +
            "    public int M()\n" +
            "    {\n" +
            "        var n = Labels.OldStrategy();\n" +
            "        return n;\n" +
            "    }\n" +
            "}\n";
        Assert.That(StrategySourceEditor.RenameClass(member, "OldStrategy", "NewStrategy", out var memberReason),
            Is.Null);
        Assert.That(memberReason, Does.Contain("OldStrategy"));

        // Old name also declared as a local.
        var local =
            "public sealed class OldStrategy\n" +
            "{\n" +
            "    public int M()\n" +
            "    {\n" +
            "        var OldStrategy = 1;\n" +
            "        return OldStrategy;\n" +
            "    }\n" +
            "}\n";
        Assert.That(StrategySourceEditor.RenameClass(local, "OldStrategy", "NewStrategy"), Is.Null);

        // Old name also declared as a parameter.
        var parameter =
            "public sealed class OldStrategy\n" +
            "{\n" +
            "    public int M(int OldStrategy) => OldStrategy;\n" +
            "}\n";
        Assert.That(StrategySourceEditor.RenameClass(parameter, "OldStrategy", "NewStrategy"), Is.Null);

        // Old name also declared as another type.
        var otherType =
            "public struct OldStrategy { }\n" +
            "public sealed class OldStrategy { }\n";
        Assert.That(StrategySourceEditor.RenameClass(otherType, "OldStrategy", "NewStrategy"), Is.Null);

        // The new name is already used as an identifier in the file.
        var used =
            "public sealed class OldStrategy\n" +
            "{\n" +
            "    public int NewStrategy = 1;\n" +
            "}\n";
        Assert.That(StrategySourceEditor.RenameClass(used, "OldStrategy", "NewStrategy", out var usedReason),
            Is.Null);
        Assert.That(usedReason, Does.Contain("NewStrategy"));
    }

    [Test]
    public void RenameClassRefusesAbsentOrAmbiguousClasses()
    {
        Assert.That(StrategySourceEditor.RenameClass(StrategyText, "Missing", "X"), Is.Null);
        var two = "public class Dup { }\nnamespace N { public class Dup { } }\n";
        Assert.That(StrategySourceEditor.RenameClass(two, "Dup", "X"), Is.Null);
    }

    [Test]
    public void ClassNamesAreValidated()
    {
        Assert.That(StrategySourceEditor.IsValidClassName("MyStrategy"), Is.True);
        Assert.That(StrategySourceEditor.IsValidClassName("_Foo2"), Is.True);
        Assert.That(StrategySourceEditor.IsValidClassName("class"), Is.False);
        Assert.That(StrategySourceEditor.IsValidClassName("1Foo"), Is.False);
        Assert.That(StrategySourceEditor.IsValidClassName("Foo-Bar"), Is.False);
        Assert.That(StrategySourceEditor.IsValidClassName(""), Is.False);
        // Contextual keywords are refused too, through Roslyn's own tables.
        foreach (var keyword in new[]
                 { "record", "file", "required", "scoped", "partial", "var", "dynamic", "nint", "nuint" })
        {
            Assert.That(StrategySourceEditor.IsValidClassName(keyword), Is.False, keyword);
        }
        // The engine base name would shadow WLStrategyBase.
        Assert.That(StrategySourceEditor.IsValidClassName("WLStrategyBase"), Is.False);
        Assert.That(StrategySourceEditor.ClassNameForPath("sub/MyStrategy.cs"), Is.EqualTo("MyStrategy"));
    }

    [Test]
    public void TemplateOptsInAndDeclaresTwoLiteralParameters()
    {
        var text = StrategyTemplate.Create("MyStrategy");

        Assert.That(text, Does.Contain("class MyStrategy : WLStrategyBase"));
        Assert.That(text, Does.Contain("[WLStudioCapabilities(1, \"wl-symbols\", \"wl-sizer\", \"wl-sizer-amount\")]"));
        Assert.That(text, Does.Contain("WLSymbolsOrDefault(\"SPY\")"));
        Assert.That(text, Does.Contain("WLSizeRuleOrDefault"));
        Assert.That(text, Does.Contain("AddParameter(\"Fast\", 10, 5, 15, 1)"));
        Assert.That(text, Does.Contain("AddParameter(\"Slow\", 30, 20, 50, 1)"));
        Assert.Throws<EditorValidationException>(() => StrategyTemplate.Create("class"));
        Assert.Throws<EditorValidationException>(() => StrategyTemplate.Create("record"));
    }

    [Test]
    public void CreateNewNeverOverwritesEvenAcrossWorkspaceInstances()
    {
        // Two StrategyWorkspace instances on one root have independent locks, so only the
        // kernel-level atomic no-replace rename can keep this to a single winner.
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "tmp", "lean-p5", "pr2-strategy-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var options = new EditorWorkspaceOptions { RootPath = root };
            var first = new StrategyWorkspace(options);
            var second = new StrategyWorkspace(options);
            using var start = new ManualResetEventSlim(false);
            var successes = 0;
            var conflicts = 0;
            var tasks = new[] { first, second }
                .SelectMany(workspace => Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
                {
                    start.Wait();
                    try
                    {
                        workspace.CreateNew("Same.cs", "public class Same { }\n");
                        Interlocked.Increment(ref successes);
                    }
                    catch (EditorConflictException)
                    {
                        Interlocked.Increment(ref conflicts);
                    }
                })))
                .ToArray();
            start.Set();
            Task.WaitAll(tasks);

            Assert.That(successes, Is.EqualTo(1), "exactly one create wins the atomic no-replace");
            Assert.That(conflicts, Is.EqualTo(7));
            Assert.That(File.ReadAllText(Path.Combine(root, "Same.cs")), Is.EqualTo("public class Same { }\n"));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Test]
    public void RenameMovesSourceAndSettingsAndKeepsTheId()
    {
        using var fixture = new Fixture();
        fixture.AddSource("A.cs", StrategyText);
        var id = fixture.WriteSettings("A.cs", new StrategySettingsData { Symbols = new[] { "SPY" } });
        var hash = fixture.Workspace.Read("A.cs").SourceHash;

        fixture.Files.Rename("A.cs", "sub/B.cs", hash);

        Assert.That(File.Exists(Path.Combine(fixture.Root, "A.cs")), Is.False);
        Assert.That(File.ReadAllText(Path.Combine(fixture.Root, "sub", "B.cs")), Is.EqualTo(StrategyText));
        var moved = fixture.Settings.Read("sub/B.cs");
        Assert.That(moved.Exists, Is.True);
        Assert.That(moved.Id, Is.EqualTo(id), "the id survives the rename");
        Assert.That(moved.Settings.Symbols, Is.EqualTo(new[] { "SPY" }));
        Assert.That(fixture.Settings.Read("A.cs").Exists, Is.False);
        // The class name inside the file is untouched.
        Assert.That(File.ReadAllText(Path.Combine(fixture.Root, "sub", "B.cs")), Does.Contain("class OldStrategy"));
    }

    [Test]
    public void RenameRefusalsLeaveTheSettingsBytesAndIdUntouchedAtTheOldPath()
    {
        using var fixture = new Fixture();
        fixture.AddSource("A.cs", StrategyText);
        fixture.AddSource("B.cs", "public class B { }\n");
        var id = fixture.WriteSettings("A.cs", new StrategySettingsData { Symbols = new[] { "SPY" } });
        var hash = fixture.Workspace.Read("A.cs").SourceHash;
        var settingsBytes = File.ReadAllBytes(fixture.SettingsFile("A.cs"));

        // Same path: 400, nothing touched.
        Assert.Throws<EditorValidationException>(() => fixture.Files.Rename("A.cs", "A.cs", hash));
        AssertSettingsUntouched(fixture, id, settingsBytes);

        // Existing target source: 409, nothing touched.
        Assert.Throws<EditorConflictException>(() => fixture.Files.Rename("A.cs", "B.cs", hash));
        AssertSettingsUntouched(fixture, id, settingsBytes);

        // Stale hash: 409, nothing touched.
        Assert.Throws<EditorConflictException>(() => fixture.Files.Rename("A.cs", "C.cs", "deadbeef"));
        AssertSettingsUntouched(fixture, id, settingsBytes);

        // The source move itself fails: the settings never moved.
        fixture.Files.FaultSeam = point => point == "source-move";
        Assert.Throws<IOException>(() => fixture.Files.Rename("A.cs", "C.cs", hash));
        fixture.Files.FaultSeam = null;
        AssertSettingsUntouched(fixture, id, settingsBytes);
        Assert.That(File.Exists(Path.Combine(fixture.Root, "A.cs")), Is.True);
        Assert.That(File.Exists(Path.Combine(fixture.Root, "C.cs")), Is.False);

        // A retry after all of that still completes the rename.
        fixture.Files.Rename("A.cs", "C.cs", hash);
        Assert.That(fixture.Settings.Read("C.cs").Id, Is.EqualTo(id));

        static void AssertSettingsUntouched(Fixture fixture, string id, byte[] settingsBytes)
        {
            Assert.That(File.ReadAllBytes(fixture.SettingsFile("A.cs")), Is.EqualTo(settingsBytes),
                "the settings bytes are unchanged at the old path");
            Assert.That(fixture.Settings.Read("A.cs").Id, Is.EqualTo(id), "the id is unchanged");
            Assert.That(fixture.Settings.Read("B.cs").Exists, Is.False);
            Assert.That(fixture.Settings.Read("C.cs").Exists, Is.False);
        }
    }

    [Test]
    public void InterruptedRenameLosesNeitherFileAndARetryCompletes()
    {
        using var fixture = new Fixture();
        fixture.AddSource("A.cs", StrategyText);
        var id = fixture.WriteSettings("A.cs", new StrategySettingsData { Symbols = new[] { "SPY" } });
        var hash = fixture.Workspace.Read("A.cs").SourceHash;
        var settingsBytes = File.ReadAllBytes(fixture.SettingsFile("A.cs"));
        fixture.Files.FaultSeam = point => point == "between-moves";

        Assert.Throws<IOException>(() => fixture.Files.Rename("A.cs", "B.cs", hash));

        // The source moved; the settings did not. Neither file is lost.
        Assert.That(File.Exists(Path.Combine(fixture.Root, "A.cs")), Is.False);
        Assert.That(File.ReadAllText(Path.Combine(fixture.Root, "B.cs")), Is.EqualTo(StrategyText));
        Assert.That(File.ReadAllBytes(fixture.SettingsFile("A.cs")), Is.EqualTo(settingsBytes),
            "the settings are still byte-identical at the old path");
        Assert.That(fixture.Settings.Read("A.cs").Id, Is.EqualTo(id));
        Assert.That(fixture.Settings.Read("B.cs").Exists, Is.False);

        // A retry recognizes the source already at the target by its hash and completes the move.
        fixture.Files.FaultSeam = null;
        fixture.Files.Rename("A.cs", "B.cs", hash);

        Assert.That(File.ReadAllText(Path.Combine(fixture.Root, "B.cs")), Is.EqualTo(StrategyText));
        Assert.That(fixture.Settings.Read("B.cs").Id, Is.EqualTo(id), "the retry completes the rename");
        Assert.That(fixture.Settings.Read("A.cs").Exists, Is.False);

        // Retrying a finished rename is a no-op success.
        fixture.Files.Rename("A.cs", "B.cs", hash);
        Assert.That(fixture.Settings.Read("B.cs").Id, Is.EqualTo(id));
    }

    [Test]
    public void InterruptedRenameBeforeTheSourceMoveLeavesEverythingInPlace()
    {
        using var fixture = new Fixture();
        fixture.AddSource("A.cs", StrategyText);
        var id = fixture.WriteSettings("A.cs", new StrategySettingsData { Symbols = new[] { "SPY" } });
        var hash = fixture.Workspace.Read("A.cs").SourceHash;
        fixture.Files.FaultSeam = point => point == "source-move";

        Assert.Throws<IOException>(() => fixture.Files.Rename("A.cs", "B.cs", hash));

        Assert.That(File.Exists(Path.Combine(fixture.Root, "A.cs")), Is.True);
        Assert.That(File.Exists(Path.Combine(fixture.Root, "B.cs")), Is.False);
        Assert.That(fixture.Settings.Read("A.cs").Id, Is.EqualTo(id));

        fixture.Files.FaultSeam = null;
        fixture.Files.Rename("A.cs", "B.cs", hash);
        Assert.That(fixture.Settings.Read("B.cs").Id, Is.EqualTo(id));
    }

    [Test]
    public void CreateNewMovesALeftOverSettingsFileAsideWithoutLoss()
    {
        using var fixture = new Fixture();
        fixture.MakeLeftover("B.cs", new StrategySettingsData { Symbols = new[] { "QQQ" } });
        var leftoverBytes = File.ReadAllBytes(fixture.SettingsFile("B.cs"));

        fixture.Files.CreateNew("B.cs", StrategyText);

        // The new file did not inherit the leftover: its settings are empty, and the leftover
        // bytes survive under a unique dot-name the settings API never reads.
        Assert.That(fixture.Settings.Read("B.cs").Exists, Is.False);
        var aside = fixture.AsideFiles();
        Assert.That(aside, Has.Length.EqualTo(1));
        Assert.That(File.ReadAllBytes(Path.Combine(fixture.Root, ".studio", "strategies", aside[0])),
            Is.EqualTo(leftoverBytes), "the leftover is preserved without loss");
        // The settings API cannot read the aside name (dot segment).
        Assert.Throws<EditorPathException>(() => fixture.Settings.Read("." + aside[0][1..^5]));
    }

    [Test]
    public void CloneDoesNotInheritLeftoverSettingsAtTheTarget()
    {
        using var fixture = new Fixture();
        fixture.AddSource("Old.cs", StrategyText);
        var sourceId = fixture.WriteSettings("Old.cs", new StrategySettingsData { Symbols = new[] { "SPY" } });
        var leftoverId = fixture.MakeLeftover("New.cs", new StrategySettingsData { Symbols = new[] { "QQQ" } });
        var leftoverBytes = File.ReadAllBytes(fixture.SettingsFile("New.cs"));

        fixture.Files.CloneFromWorkspace("Old.cs", "New.cs");

        var copy = fixture.Settings.Read("New.cs");
        Assert.That(copy.Exists, Is.True);
        Assert.That(copy.Id, Is.Not.EqualTo(sourceId), "the copy gets a new id");
        Assert.That(copy.Id, Is.Not.EqualTo(leftoverId), "the leftover id is not inherited");
        Assert.That(copy.Settings.Symbols, Is.EqualTo(new[] { "SPY" }), "the source's settings are copied");
        var aside = fixture.AsideFiles();
        Assert.That(aside, Has.Length.EqualTo(1));
        Assert.That(File.ReadAllBytes(Path.Combine(fixture.Root, ".studio", "strategies", aside[0])),
            Is.EqualTo(leftoverBytes), "the leftover is preserved without loss");
    }

    [Test]
    public void RenameDoesNotInheritLeftoverSettingsAtTheTarget()
    {
        using var fixture = new Fixture();
        fixture.AddSource("A.cs", StrategyText);
        var id = fixture.WriteSettings("A.cs", new StrategySettingsData { Symbols = new[] { "SPY" } });
        var leftoverId = fixture.MakeLeftover("B.cs", new StrategySettingsData { Symbols = new[] { "QQQ" } });
        var leftoverBytes = File.ReadAllBytes(fixture.SettingsFile("B.cs"));
        var hash = fixture.Workspace.Read("A.cs").SourceHash;

        fixture.Files.Rename("A.cs", "B.cs", hash);

        var moved = fixture.Settings.Read("B.cs");
        Assert.That(moved.Id, Is.EqualTo(id), "the rename keeps its own id");
        Assert.That(moved.Id, Is.Not.EqualTo(leftoverId), "the leftover id is not inherited");
        Assert.That(moved.Settings.Symbols, Is.EqualTo(new[] { "SPY" }));
        var aside = fixture.AsideFiles();
        Assert.That(aside, Has.Length.EqualTo(1));
        Assert.That(File.ReadAllBytes(Path.Combine(fixture.Root, ".studio", "strategies", aside[0])),
            Is.EqualTo(leftoverBytes), "the leftover is preserved without loss");
    }

    [Test]
    public void DeleteMovesBothFilesToTrashAndRestoreBringsThemBack()
    {
        using var fixture = new Fixture();
        fixture.AddSource("A.cs", StrategyText);
        var id = fixture.WriteSettings("A.cs", new StrategySettingsData { Symbols = new[] { "SPY" } });
        var hash = fixture.Workspace.Read("A.cs").SourceHash;

        var entryId = fixture.Files.Delete("A.cs", hash);

        Assert.That(File.Exists(Path.Combine(fixture.Root, "A.cs")), Is.False);
        Assert.That(fixture.Settings.Read("A.cs").Exists, Is.False);
        var entry = fixture.Files.ListTrash().Single();
        Assert.That(entry.Id, Is.EqualTo(entryId));
        Assert.That(entry.Path, Is.EqualTo("A.cs"));
        Assert.That(entry.HasSettings, Is.True);
        var entryDir = Path.Combine(fixture.Root, ".studio", "trash", entryId);
        Assert.That(File.Exists(Path.Combine(entryDir, "origin.json")), Is.True);
        Assert.That(File.Exists(Path.Combine(entryDir, "source")), Is.True);
        Assert.That(File.Exists(Path.Combine(entryDir, "settings")), Is.True);

        var restored = fixture.Files.RestoreTrash(entryId, null);

        Assert.That(restored, Is.EqualTo("A.cs"));
        Assert.That(File.ReadAllText(Path.Combine(fixture.Root, "A.cs")), Is.EqualTo(StrategyText));
        Assert.That(fixture.Settings.Read("A.cs").Id, Is.EqualTo(id), "the id survives delete and restore");
        Assert.That(fixture.Files.ListTrash(), Is.Empty, "the entry is removed once everything is back");
    }

    [Test]
    public void RestoreRefusalLeavesTheTrashEntryComplete()
    {
        using var fixture = new Fixture();
        fixture.AddSource("A.cs", StrategyText);
        fixture.WriteSettings("A.cs", new StrategySettingsData { Symbols = new[] { "SPY" } });
        var hash = fixture.Workspace.Read("A.cs").SourceHash;
        var entryId = fixture.Files.Delete("A.cs", hash);
        var entryDir = Path.Combine(fixture.Root, ".studio", "trash", entryId);

        // The source is already back with the recorded bytes, but a different settings file sits
        // at the target: the restore is refused before either entry file moves.
        fixture.AddSource("A.cs", StrategyText);
        fixture.WriteSettings("A.cs", new StrategySettingsData { Symbols = new[] { "QQQ" } });

        Assert.Throws<EditorConflictException>(() => fixture.Files.RestoreTrash(entryId, null));

        Assert.That(File.Exists(Path.Combine(entryDir, "source")), Is.True, "the entry source is still there");
        Assert.That(File.Exists(Path.Combine(entryDir, "settings")), Is.True, "the entry settings are still there");
        Assert.That(fixture.Files.ListTrash().Single().Id, Is.EqualTo(entryId), "the entry is kept");
        Assert.That(fixture.Settings.Read("A.cs").Settings.Symbols, Is.EqualTo(new[] { "QQQ" }),
            "the existing settings are untouched");
    }

    [Test]
    public void RestoreUsesLeftoverSettingsWithTheSameHashAndAsidesADifferentOne()
    {
        // Same hash: the leftover is the entry's own settings coming back — used, not asided.
        using (var fixture = new Fixture())
        {
            fixture.AddSource("A.cs", StrategyText);
            var id = fixture.WriteSettings("A.cs", new StrategySettingsData { Symbols = new[] { "SPY" } });
            var hash = fixture.Workspace.Read("A.cs").SourceHash;
            var entryId = fixture.Files.Delete("A.cs", hash);
            var entryDir = Path.Combine(fixture.Root, ".studio", "trash", entryId);
            // Put the entry's settings bytes back at the target path by hand (source still absent).
            File.Copy(Path.Combine(entryDir, "settings"), fixture.SettingsFile("A.cs"));

            fixture.Files.RestoreTrash(entryId, null);

            Assert.That(fixture.Settings.Read("A.cs").Id, Is.EqualTo(id), "the same-hash leftover is used");
            Assert.That(fixture.AsideFiles(), Is.Empty, "nothing was moved aside");
            Assert.That(fixture.Files.ListTrash(), Is.Empty);
        }

        // Different hash: the leftover is moved aside without loss and the entry's settings return.
        using (var fixture = new Fixture())
        {
            fixture.AddSource("A.cs", StrategyText);
            var id = fixture.WriteSettings("A.cs", new StrategySettingsData { Symbols = new[] { "SPY" } });
            var hash = fixture.Workspace.Read("A.cs").SourceHash;
            var entryId = fixture.Files.Delete("A.cs", hash);
            var leftoverId = fixture.MakeLeftover("A.cs", new StrategySettingsData { Symbols = new[] { "QQQ" } });
            var leftoverBytes = File.ReadAllBytes(fixture.SettingsFile("A.cs"));

            fixture.Files.RestoreTrash(entryId, null);

            var restored = fixture.Settings.Read("A.cs");
            Assert.That(restored.Id, Is.EqualTo(id), "the entry's own settings are restored");
            Assert.That(restored.Id, Is.Not.EqualTo(leftoverId));
            Assert.That(restored.Settings.Symbols, Is.EqualTo(new[] { "SPY" }));
            var aside = fixture.AsideFiles();
            Assert.That(aside, Has.Length.EqualTo(1));
            Assert.That(File.ReadAllBytes(Path.Combine(fixture.Root, ".studio", "strategies", aside[0])),
                Is.EqualTo(leftoverBytes), "the different leftover is preserved without loss");
            Assert.That(fixture.Files.ListTrash(), Is.Empty);
        }
    }

    [Test]
    public void InterruptedDeleteIsRecoverableAndLosesNeitherFile()
    {
        using var fixture = new Fixture();
        fixture.AddSource("A.cs", StrategyText);
        var id = fixture.WriteSettings("A.cs", new StrategySettingsData { Symbols = new[] { "SPY" } });
        var hash = fixture.Workspace.Read("A.cs").SourceHash;
        var calls = 0;
        fixture.Files.FaultSeam = _ =>
        {
            calls++;
            return calls == 2; // fail between the source move and the settings move
        };

        Assert.Throws<IOException>(() => fixture.Files.Delete("A.cs", hash));

        // Source is in the trash entry, settings still in place, origin recorded.
        var entry = fixture.Files.ListTrash().Single();
        var entryDir = Path.Combine(fixture.Root, ".studio", "trash", entry.Id);
        Assert.That(File.Exists(Path.Combine(entryDir, "source")), Is.True);
        Assert.That(File.Exists(Path.Combine(entryDir, "settings")), Is.False);
        Assert.That(File.Exists(Path.Combine(fixture.Root, "A.cs")), Is.False);
        Assert.That(fixture.Settings.Read("A.cs").Id, Is.EqualTo(id), "settings never moved");

        fixture.Files.FaultSeam = null;
        fixture.Files.RestoreTrash(entry.Id, null);

        Assert.That(File.ReadAllText(Path.Combine(fixture.Root, "A.cs")), Is.EqualTo(StrategyText));
        Assert.That(fixture.Settings.Read("A.cs").Id, Is.EqualTo(id));
        Assert.That(fixture.Files.ListTrash(), Is.Empty);
    }

    [Test]
    public void DeleteBeforeAnyMoveIsRecoverableToo()
    {
        using var fixture = new Fixture();
        fixture.AddSource("A.cs", StrategyText);
        var hash = fixture.Workspace.Read("A.cs").SourceHash;
        fixture.Files.FaultSeam = _ => true; // fail right after origin.json, before any move

        Assert.Throws<IOException>(() => fixture.Files.Delete("A.cs", hash));

        var entry = fixture.Files.ListTrash().Single();
        Assert.That(File.Exists(Path.Combine(fixture.Root, "A.cs")), Is.True, "nothing moved");

        fixture.Files.FaultSeam = null;
        fixture.Files.RestoreTrash(entry.Id, null);
        Assert.That(File.ReadAllText(Path.Combine(fixture.Root, "A.cs")), Is.EqualTo(StrategyText));
        Assert.That(fixture.Files.ListTrash(), Is.Empty);
    }

    [Test]
    public void RestoreRefusesToOverwriteADifferentTarget()
    {
        using var fixture = new Fixture();
        fixture.AddSource("A.cs", StrategyText);
        var hash = fixture.Workspace.Read("A.cs").SourceHash;
        var entryId = fixture.Files.Delete("A.cs", hash);
        fixture.AddSource("A.cs", "public class SomeoneElse { }\n");

        Assert.Throws<EditorConflictException>(() => fixture.Files.RestoreTrash(entryId, null));
        Assert.That(File.ReadAllText(Path.Combine(fixture.Root, "A.cs")),
            Is.EqualTo("public class SomeoneElse { }\n"), "the existing file is untouched");
        Assert.That(fixture.Files.ListTrash().Single().Id, Is.EqualTo(entryId), "the entry is kept");
    }

    [Test]
    public void RestoreAcceptsANewTargetPath()
    {
        using var fixture = new Fixture();
        fixture.AddSource("A.cs", StrategyText);
        var hash = fixture.Workspace.Read("A.cs").SourceHash;
        var entryId = fixture.Files.Delete("A.cs", hash);

        var restored = fixture.Files.RestoreTrash(entryId, "sub/Restored.cs");

        Assert.That(restored, Is.EqualTo("sub/Restored.cs"));
        Assert.That(File.ReadAllText(Path.Combine(fixture.Root, "sub", "Restored.cs")), Is.EqualTo(StrategyText));
    }

    [Test]
    public void DeleteRequiresTheSourceHash()
    {
        using var fixture = new Fixture();
        fixture.AddSource("A.cs", StrategyText);
        Assert.Throws<EditorConflictException>(() => fixture.Files.Delete("A.cs", "deadbeef"));
        Assert.That(File.Exists(Path.Combine(fixture.Root, "A.cs")), Is.True);
        Assert.That(fixture.Files.ListTrash(), Is.Empty);
    }

    [Test]
    public void CloneRenamesTheClassAndCopiesSettingsWithANewId()
    {
        using var fixture = new Fixture();
        fixture.AddSource("Old.cs", StrategyText);
        var sourceId = fixture.WriteSettings("Old.cs", new StrategySettingsData { Symbols = new[] { "SPY" } });

        var created = fixture.Files.CloneFromWorkspace("Old.cs", "NewStrategy.cs");

        var text = File.ReadAllText(Path.Combine(fixture.Root, "NewStrategy.cs"));
        Assert.That(text, Does.Contain("class NewStrategy"));
        Assert.That(text, Does.Not.Contain("OldStrategy"));
        var source = fixture.Settings.Read("Old.cs");
        var copy = fixture.Settings.Read("NewStrategy.cs");
        Assert.That(copy.Exists, Is.True);
        Assert.That(copy.Id, Is.Not.EqualTo(sourceId), "the copy gets a new id");
        Assert.That(copy.Settings.Symbols, Is.EqualTo(new[] { "SPY" }));
        Assert.That(source.Id, Is.EqualTo(sourceId), "the source settings are untouched");
        Assert.That(created.SourceHash, Is.EqualTo(SourceHash.Compute(
            File.ReadAllBytes(Path.Combine(fixture.Root, "NewStrategy.cs")))));
    }

    [Test]
    public void CloneRefusesCorruptSettingsAndExistingTargets()
    {
        using var fixture = new Fixture();
        fixture.AddSource("Old.cs", StrategyText);
        var settingsPath = fixture.SettingsFile("Old.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        File.WriteAllText(settingsPath, "garbage");

        Assert.Throws<EditorValidationException>(() => fixture.Files.CloneFromWorkspace("Old.cs", "New.cs"));
        Assert.That(File.Exists(Path.Combine(fixture.Root, "New.cs")), Is.False,
            "a refused clone creates no source file");

        File.Delete(settingsPath);
        fixture.AddSource("New.cs", "public class New { }\n");
        Assert.Throws<EditorConflictException>(() => fixture.Files.CloneFromWorkspace("Old.cs", "New.cs"));
    }

    [Test]
    public void CloneRefusesSourcesWithoutOneStrategyClass()
    {
        using var fixture = new Fixture();
        fixture.AddSource("Plain.cs", "public class Plain { }\n");

        Assert.Throws<EditorValidationException>(() => fixture.Files.CloneFromWorkspace("Plain.cs", "New.cs"));
    }

    [Test]
    public void CloneRefusesWhenTheClassRenameWouldChangeMeaning()
    {
        using var fixture = new Fixture();
        fixture.AddSource("Old.cs",
            "public static class Labels\n" +
            "{\n" +
            "    public static int OldStrategy() => 1;\n" +
            "}\n" +
            StrategyText);

        Assert.Throws<EditorValidationException>(() => fixture.Files.CloneFromWorkspace("Old.cs", "New.cs"));
        Assert.That(File.Exists(Path.Combine(fixture.Root, "New.cs")), Is.False);
    }
}
