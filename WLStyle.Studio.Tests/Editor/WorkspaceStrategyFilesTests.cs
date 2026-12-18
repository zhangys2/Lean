using System.Text;
using NUnit.Framework;
using WLStyle.Studio.Editor;

namespace WLStyle.Studio.Tests.Editor;

/// <summary>
/// Strategy source editing and file lifecycle: the semantic class rename (exactly the tokens
/// whose symbol is the strategy class, verified by recompile), template shape, no-replace creates,
/// rename keeping the settings id behind a recovery record that every lock-taking operation
/// finishes first, delete to a recoverable trash, restore rules (any target file is a 409 while
/// the entry holds its source; leftovers never inherited), and crash/failure paths losing neither
/// file.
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
            Log = new List<string>();
            Workspace = new StrategyWorkspace(Options, message =>
            {
                lock (Log)
                {
                    Log.Add(message);
                }
            });
            Settings = new StudioSettingsStore(Workspace);
            var buildRoot = Path.Combine(Path.GetDirectoryName(Root)!, "build-" + Guid.NewGuid().ToString("N"));
            Files = new WorkspaceStrategyFiles(Workspace, Settings,
                new CompileService(Workspace, new CompileOptions
                {
                    DotnetPath = "dotnet",
                    BuildRoot = buildRoot,
                    RunAssemblyReferences = StubEngine.ReferencePaths
                }),
                Options);
        }

        public string Root { get; }
        public EditorWorkspaceOptions Options { get; }
        public List<string> Log { get; }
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

        /// <summary>The rename recovery record.</summary>
        public string RecordFile => Path.Combine(Root, ".studio", "rename.json");

        /// <summary>Broken rename records moved aside by the recovery.</summary>
        public string[] BrokenRecords =>
            Directory.Exists(Path.Combine(Root, ".studio"))
                ? Directory.GetFiles(Path.Combine(Root, ".studio"), ".rename-*-broken.json")
                    .Select(Path.GetFileName).ToArray()!
                : Array.Empty<string>();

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

        public string SourcePath(string relativePath) =>
            Path.Combine(Root, Path.Combine(relativePath.Split('/')));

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

    private static IReadOnlyDictionary<string, byte[]> Sources(params (string Path, string Text)[] files) =>
        files.ToDictionary(file => file.Path, file => Encoding.UTF8.GetBytes(file.Text), StringComparer.Ordinal);

    private static string? Rename(string text, string newName, out string? reason,
        string path = "Old.cs") =>
        StrategySourceEditor.RenameStrategyClass(Sources((path, text)), path, newName,
            StubEngine.References, out reason);

    [Test]
    public void RenameStrategyClassRenamesExactlyTheClassTokens()
    {
        var renamed = Rename(StrategyText, "NewStrategy", out var reason);

        Assert.That(renamed, Is.Not.Null, reason);
        Assert.That(renamed!, Does.Contain("class NewStrategy"));
        Assert.That(renamed!, Does.Contain("public NewStrategy()"));
        Assert.That(renamed!, Does.Contain("new NewStrategy()"));
        Assert.That(renamed!, Does.Not.Contain("OldStrategy"));
        // Unrelated identifiers are untouched.
        Assert.That(renamed!, Does.Contain("AddParameter(\"Fast\", 10, 5, 15, 1)"));
    }

    [Test]
    public void RenameStrategyClassRenamesQualifiedSelfReferencesButNotForeignOnes()
    {
        var text =
            "using QuantConnect.Algorithm.WLStyle;\n" +
            "namespace WorkspaceStrategies\n" +
            "{\n" +
            "    public sealed class OldStrategy : WLStrategyBase\n" +
            "    {\n" +
            "        public OldStrategy Make()\n" +
            "        {\n" +
            "            var a = new WorkspaceStrategies.OldStrategy();\n" +
            "            var b = new OtherNs.OldStrategy();\n" +
            "            return a;\n" +
            "        }\n" +
            "    }\n" +
            "}\n";
        var renamed = Rename(text, "NewStrategy", out var reason);

        Assert.That(renamed, Is.Not.Null, reason);
        // The class's own namespace on the left of the dot: renamed.
        Assert.That(renamed!, Does.Contain("new WorkspaceStrategies.NewStrategy()"));
        // A foreign left side binds to something else (here: nothing — a pre-existing error the
        // rename neither introduces nor fixes): left untouched, meaning preserved.
        Assert.That(renamed!, Does.Contain("new OtherNs.OldStrategy()"));
        Assert.That(renamed!, Does.Contain("class NewStrategy"));
    }

    [Test]
    public void RenameStrategyClassRenamesGlobalQualifiedAndNameofReferences()
    {
        var text =
            "using QuantConnect.Algorithm.WLStyle;\n" +
            "namespace WorkspaceStrategies\n" +
            "{\n" +
            "    public sealed class OldStrategy : WLStrategyBase\n" +
            "    {\n" +
            "        public OldStrategy Make() => new global::WorkspaceStrategies.OldStrategy();\n" +
            "        protected override void Initialize(BarHistory bars)\n" +
            "        {\n" +
            "            var n = nameof(OldStrategy);\n" +
            "        }\n" +
            "    }\n" +
            "}\n";
        var renamed = Rename(text, "NewStrategy", out var reason);

        Assert.That(renamed, Is.Not.Null, reason);
        Assert.That(renamed!, Does.Contain("new global::WorkspaceStrategies.NewStrategy()"));
        Assert.That(renamed!, Does.Contain("nameof(NewStrategy)"));
        Assert.That(renamed!, Does.Not.Contain("OldStrategy"));
    }

    [Test]
    public void RenameStrategyClassRenamesTheDestructor()
    {
        var text =
            "using QuantConnect.Algorithm.WLStyle;\n" +
            "namespace WorkspaceStrategies\n" +
            "{\n" +
            "    public sealed class OldStrategy : WLStrategyBase\n" +
            "    {\n" +
            "        ~OldStrategy() { }\n" +
            "        protected override void Initialize(BarHistory bars) { }\n" +
            "    }\n" +
            "}\n";
        var renamed = Rename(text, "NewStrategy", out var reason);

        Assert.That(renamed, Is.Not.Null, reason);
        Assert.That(renamed!, Does.Contain("~NewStrategy()"));
        Assert.That(renamed!, Does.Not.Contain("~OldStrategy"));
    }

    [Test]
    public void RenameStrategyClassLeavesConditionalAccessMemberNamesAlone()
    {
        // The strategy class is named Tag; o?.Tag binds to Order's member, not to the class, so
        // it must not be renamed — the old token-based rewrite mistranslated exactly this.
        var text =
            "using QuantConnect.Algorithm.WLStyle;\n" +
            "namespace WorkspaceStrategies\n" +
            "{\n" +
            "    public sealed class Tag : WLStrategyBase\n" +
            "    {\n" +
            "        protected override void Initialize(BarHistory bars)\n" +
            "        {\n" +
            "            var orders = new Order[1];\n" +
            "            var any = System.Linq.Enumerable.Any(orders, o => o?.Tag == \"x\");\n" +
            "        }\n" +
            "    }\n" +
            "    public sealed class Order\n" +
            "    {\n" +
            "        public string Tag => \"x\";\n" +
            "    }\n" +
            "}\n";
        var renamed = Rename(text, "MyTag", out var reason, path: "Tag.cs");

        Assert.That(renamed, Is.Not.Null, reason);
        Assert.That(renamed!, Does.Contain("class MyTag"));
        Assert.That(renamed!, Does.Contain("o?.Tag"));
        Assert.That(renamed!, Does.Not.Contain("o?.MyTag"));
    }

    [Test]
    public void RenameStrategyClassLeavesObjectInitializerNamesAlone()
    {
        // new Position { Old = 1 } names Position's member; renaming the strategy class Old must
        // not rewrite it.
        var text =
            "using QuantConnect.Algorithm.WLStyle;\n" +
            "namespace WorkspaceStrategies\n" +
            "{\n" +
            "    public sealed class Old : WLStrategyBase\n" +
            "    {\n" +
            "        protected override void Initialize(BarHistory bars)\n" +
            "        {\n" +
            "            var p = new Position { Old = 1 };\n" +
            "        }\n" +
            "    }\n" +
            "    public sealed class Position\n" +
            "    {\n" +
            "        public int Old { get; set; }\n" +
            "    }\n" +
            "}\n";
        var renamed = Rename(text, "New", out var reason);

        Assert.That(renamed, Is.Not.Null, reason);
        Assert.That(renamed!, Does.Contain("public sealed class New : WLStrategyBase"));
        Assert.That(renamed!, Does.Contain("new Position { Old = 1 }"));
        Assert.That(renamed!, Does.Not.Contain("New = 1"));
    }

    [Test]
    public void RenameStrategyClassLeavesPatternVariablesAlone()
    {
        // if (value is int OldStrategy) declares a pattern variable; it and its uses bind to that
        // local, so the rename leaves them and still renames the class.
        var text =
            "using QuantConnect.Algorithm.WLStyle;\n" +
            "namespace WorkspaceStrategies\n" +
            "{\n" +
            "    public sealed class OldStrategy : WLStrategyBase\n" +
            "    {\n" +
            "        protected override void Initialize(BarHistory bars)\n" +
            "        {\n" +
            "            object value = 1;\n" +
            "            if (value is int OldStrategy)\n" +
            "            {\n" +
            "                var x = OldStrategy;\n" +
            "            }\n" +
            "        }\n" +
            "    }\n" +
            "}\n";
        var renamed = Rename(text, "NewStrategy", out var reason);

        Assert.That(renamed, Is.Not.Null, reason);
        Assert.That(renamed!, Does.Contain("class NewStrategy"));
        Assert.That(renamed!, Does.Contain("is int OldStrategy"));
        Assert.That(renamed!, Does.Contain("var x = OldStrategy;"));
    }

    [Test]
    public void RenameStrategyClassLeavesOtherDeclarationsWithTheOldNameAlone()
    {
        // The old name also declared as a member of another type: member and uses bind to that
        // member, so they are untouched and the rename still preserves meaning.
        var member =
            "using QuantConnect.Algorithm.WLStyle;\n" +
            "namespace WorkspaceStrategies\n" +
            "{\n" +
            "    public static class Labels\n" +
            "    {\n" +
            "        public static int OldStrategy() => 1;\n" +
            "    }\n" +
            "    public sealed class OldStrategy : WLStrategyBase\n" +
            "    {\n" +
            "        public int M()\n" +
            "        {\n" +
            "            var n = Labels.OldStrategy();\n" +
            "            return n;\n" +
            "        }\n" +
            "    }\n" +
            "}\n";
        var renamed = Rename(member, "NewStrategy", out var reason);
        Assert.That(renamed, Is.Not.Null, reason);
        Assert.That(renamed!, Does.Contain("class NewStrategy"));
        Assert.That(renamed!, Does.Contain("public static int OldStrategy()"));
        Assert.That(renamed!, Does.Contain("Labels.OldStrategy()"));

        // Old name also declared as a local.
        var local =
            "using QuantConnect.Algorithm.WLStyle;\n" +
            "namespace WorkspaceStrategies\n" +
            "{\n" +
            "    public sealed class OldStrategy : WLStrategyBase\n" +
            "    {\n" +
            "        public int M()\n" +
            "        {\n" +
            "            var OldStrategy = 1;\n" +
            "            return OldStrategy;\n" +
            "        }\n" +
            "    }\n" +
            "}\n";
        renamed = Rename(local, "NewStrategy", out reason);
        Assert.That(renamed, Is.Not.Null, reason);
        Assert.That(renamed!, Does.Contain("class NewStrategy"));
        Assert.That(renamed!, Does.Contain("var OldStrategy = 1;"));
        Assert.That(renamed!, Does.Contain("return OldStrategy;"));

        // Old name also declared as a parameter.
        var parameter =
            "using QuantConnect.Algorithm.WLStyle;\n" +
            "namespace WorkspaceStrategies\n" +
            "{\n" +
            "    public sealed class OldStrategy : WLStrategyBase\n" +
            "    {\n" +
            "        public int M(int OldStrategy) => OldStrategy;\n" +
            "    }\n" +
            "}\n";
        renamed = Rename(parameter, "NewStrategy", out reason);
        Assert.That(renamed, Is.Not.Null, reason);
        Assert.That(renamed!, Does.Contain("class NewStrategy"));
        Assert.That(renamed!, Does.Contain("int OldStrategy) => OldStrategy;"));
    }

    [Test]
    public void RenameStrategyClassRefusesWhenTheRecompileIntroducesErrors()
    {
        // The new name is already used as a member of the class: the renamed compilation gains
        // CS0542, so the rename is refused with the reason.
        var used =
            "using QuantConnect.Algorithm.WLStyle;\n" +
            "namespace WorkspaceStrategies\n" +
            "{\n" +
            "    public sealed class OldStrategy : WLStrategyBase\n" +
            "    {\n" +
            "        public int NewStrategy = 1;\n" +
            "        protected override void Initialize(BarHistory bars) { }\n" +
            "    }\n" +
            "}\n";
        var renamed = Rename(used, "NewStrategy", out var reason);

        Assert.That(renamed, Is.Null);
        Assert.That(reason, Does.Contain("compile error"));
    }

    [Test]
    public void RenameStrategyClassRefusesWhenThereIsNoSingleStrategy()
    {
        Assert.That(Rename("public class Plain { }\n", "X", out var plainReason, path: "Plain.cs"),
            Is.Null);
        Assert.That(plainReason, Does.Contain("strategy class"));

        var two =
            "using QuantConnect.Algorithm.WLStyle;\n" +
            "namespace WorkspaceStrategies\n" +
            "{\n" +
            "    public sealed class One : WLStrategyBase { }\n" +
            "    public sealed class Two : WLStrategyBase { }\n" +
            "}\n";
        Assert.That(Rename(two, "X", out var twoReason, path: "Two.cs"), Is.Null);
        Assert.That(twoReason, Is.EqualTo(StrategySemantics.SeveralStrategiesReason));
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

        Assert.That(File.Exists(fixture.SourcePath("A.cs")), Is.False);
        Assert.That(File.ReadAllText(fixture.SourcePath("sub/B.cs")), Is.EqualTo(StrategyText));
        var moved = fixture.Settings.Read("sub/B.cs");
        Assert.That(moved.Exists, Is.True);
        Assert.That(moved.Id, Is.EqualTo(id), "the id survives the rename");
        Assert.That(moved.Settings.Symbols, Is.EqualTo(new[] { "SPY" }));
        Assert.That(fixture.Settings.Read("A.cs").Exists, Is.False);
        Assert.That(File.Exists(fixture.RecordFile), Is.False, "the recovery record is removed");
        // The class name inside the file is untouched.
        Assert.That(File.ReadAllText(fixture.SourcePath("sub/B.cs")), Does.Contain("class OldStrategy"));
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

        // The source move itself fails: undone in the same call, settings never moved.
        fixture.Files.FaultSeam = point => point == "source-move";
        Assert.Throws<IOException>(() => fixture.Files.Rename("A.cs", "C.cs", hash));
        fixture.Files.FaultSeam = null;
        AssertSettingsUntouched(fixture, id, settingsBytes);
        Assert.That(File.Exists(fixture.SourcePath("A.cs")), Is.True);
        Assert.That(File.Exists(fixture.SourcePath("C.cs")), Is.False);
        Assert.That(File.Exists(fixture.RecordFile), Is.False, "the undo removed the record");

        // A retry after all of that still completes the rename.
        fixture.Files.Rename("A.cs", "C.cs", hash);
        Assert.That(fixture.Settings.Read("C.cs").Id, Is.EqualTo(id));

        static void AssertSettingsUntouched(Fixture fixture, string id, byte[] settingsBytes)
        {
            Assert.That(File.ReadAllBytes(fixture.SettingsFile("A.cs")), Is.EqualTo(settingsBytes),
                "the settings bytes are unchanged at the old path");
            Assert.That(fixture.Settings.Read("A.cs").Id, Is.EqualTo(id), "the id is unchanged");
            Assert.That(File.Exists(fixture.SourcePath("A.cs")), Is.True, "the source stays put");
            Assert.That(fixture.Settings.Read("B.cs").Exists, Is.False);
            Assert.That(fixture.Settings.Read("C.cs").Exists, Is.False);
        }
    }

    [Test]
    public void RenameWritesARecoveryRecordBeforeTheFirstMove()
    {
        using var fixture = new Fixture();
        fixture.AddSource("A.cs", StrategyText);
        var id = fixture.WriteSettings("A.cs", new StrategySettingsData { Symbols = new[] { "SPY" } });
        var hash = fixture.Workspace.Read("A.cs").SourceHash;
        fixture.Files.FaultSeam = point =>
            point == "after-source" ? throw new WorkspaceStrategyFiles.SimulatedCrashException(point) : false;

        Assert.Throws<WorkspaceStrategyFiles.SimulatedCrashException>(
            () => fixture.Files.Rename("A.cs", "B.cs", hash));

        // The record was written and synced before the first move and survives the crash.
        // (Direct file checks only: any lock-taking operation would finish the rename first.)
        Assert.That(File.Exists(fixture.RecordFile), Is.True);
        var record = File.ReadAllText(fixture.RecordFile);
        Assert.That(record, Does.Contain("\"from\": \"A.cs\""));
        Assert.That(record, Does.Contain("\"to\": \"B.cs\""));
        Assert.That(record, Does.Contain(hash));
        // The source moved; the settings did not. Neither file is lost.
        Assert.That(File.Exists(fixture.SourcePath("A.cs")), Is.False);
        Assert.That(File.ReadAllText(fixture.SourcePath("B.cs")), Is.EqualTo(StrategyText));
        Assert.That(File.Exists(fixture.SettingsFile("A.cs")), Is.True, "the settings are still at the old path");
        Assert.That(File.ReadAllText(fixture.SettingsFile("A.cs")), Does.Contain(id));

        // The next operation of any kind finishes the rename first.
        fixture.Files.FaultSeam = null;
        _ = fixture.Workspace.ListFiles();

        Assert.That(File.Exists(fixture.RecordFile), Is.False);
        Assert.That(fixture.Settings.Read("B.cs").Id, Is.EqualTo(id), "the finish moved the settings");
        Assert.That(fixture.Settings.Read("A.cs").Exists, Is.False);
        // A retry of the rename itself now finds the source gone: a missing source is a 404.
        Assert.Throws<EditorNotFoundException>(() => fixture.Files.Rename("A.cs", "B.cs", hash));
        Assert.That(fixture.Settings.Read("B.cs").Id, Is.EqualTo(id));
    }

    [Test]
    public void CrashAtEveryStepOfARenameIsFinishedByTheNextOperationOfAnyKind()
    {
        var steps = new[] { "after-record", "after-leftover", "after-source", "after-settings" };
        foreach (var step in steps)
        {
            var operations = new (string Name, Action<Fixture> Run)[]
            {
                ("list", f => _ = f.Workspace.ListFiles()),
                ("read", f =>
                {
                    try { _ = f.Workspace.Read("A.cs"); } catch (EditorNotFoundException) { }
                }),
                ("write", f =>
                {
                    var current = f.Workspace.Read("B.cs").SourceHash;
                    _ = f.Workspace.Write("B.cs", new SaveFileRequest(StrategyText, current));
                }),
                ("snapshot", f => _ = f.Workspace.SnapshotScoped("B.cs")),
                ("settings-read", f => _ = f.Settings.Read("B.cs")),
                ("settings-write", f =>
                {
                    var snapshot = f.Settings.Read("B.cs");
                    _ = f.Settings.Write("B.cs", snapshot.Revision, snapshot.Settings);
                }),
                ("run-id", f => _ = f.Settings.GetOrCreateId("B.cs")),
                ("create", f => _ = f.Files.CreateNew("Other.cs", "public class Other { }\n")),
                ("clone", f => _ = f.Files.CloneFromWorkspace("B.cs", "Clone.cs")),
                ("rename", f =>
                {
                    try { f.Files.Rename("A.cs", "C.cs", "deadbeef"); }
                    catch (Exception exception) when (exception is EditorNotFoundException or EditorConflictException) { }
                }),
                ("delete", f =>
                {
                    try { f.Files.Delete("A.cs", "deadbeef"); }
                    catch (Exception exception) when (exception is EditorNotFoundException or EditorConflictException) { }
                }),
                ("trash-list", f => _ = f.Files.ListTrash()),
                ("restore", f =>
                {
                    f.AddSource("Extra.cs", "public class Extra { }\n");
                    var extraHash = f.Workspace.Read("Extra.cs").SourceHash;
                    var entry = f.Files.Delete("Extra.cs", extraHash);
                    f.Files.RestoreTrash(entry, null);
                })
            };
            foreach (var (name, run) in operations)
            {
                using var fixture = new Fixture();
                fixture.AddSource("A.cs", StrategyText);
                var id = fixture.WriteSettings("A.cs", new StrategySettingsData { Symbols = new[] { "SPY" } });
                var leftoverId = fixture.MakeLeftover("B.cs", new StrategySettingsData { Symbols = new[] { "QQQ" } });
                var leftoverBytes = File.ReadAllBytes(fixture.SettingsFile("B.cs"));
                var hash = fixture.Workspace.Read("A.cs").SourceHash;
                fixture.Files.FaultSeam = point =>
                    point == step ? throw new WorkspaceStrategyFiles.SimulatedCrashException(point) : false;

                Assert.Throws<WorkspaceStrategyFiles.SimulatedCrashException>(
                    () => fixture.Files.Rename("A.cs", "B.cs", hash), step + "/" + name);
                fixture.Files.FaultSeam = null;

                run(fixture);

                var context = step + "/" + name;
                Assert.That(File.Exists(fixture.SourcePath("B.cs")), Is.True, context);
                Assert.That(File.ReadAllText(fixture.SourcePath("B.cs")), Is.EqualTo(StrategyText), context);
                Assert.That(File.Exists(fixture.SourcePath("A.cs")), Is.False, context);
                Assert.That(fixture.Settings.Read("B.cs").Id, Is.EqualTo(id), context);
                Assert.That(fixture.Settings.Read("B.cs").Id, Is.Not.EqualTo(leftoverId), context);
                Assert.That(fixture.Settings.Read("A.cs").Exists, Is.False, context);
                Assert.That(File.Exists(fixture.RecordFile), Is.False, context);
                var aside = fixture.AsideFiles();
                Assert.That(aside, Has.Length.EqualTo(1), context + ": the leftover is preserved");
                Assert.That(File.ReadAllBytes(Path.Combine(fixture.Root, ".studio", "strategies", aside[0])),
                    Is.EqualTo(leftoverBytes), context + ": the leftover bytes survive");
            }
        }
    }

    [Test]
    public void ARunOrSaveBetweenTheTwoRenameMovesCannotForkTheId()
    {
        using var fixture = new Fixture();
        fixture.AddSource("A.cs", StrategyText);
        var id = fixture.WriteSettings("A.cs", new StrategySettingsData { Symbols = new[] { "SPY" } });
        var hash = fixture.Workspace.Read("A.cs").SourceHash;
        fixture.Files.FaultSeam = point =>
            point == "after-source" ? throw new WorkspaceStrategyFiles.SimulatedCrashException(point) : false;
        Assert.Throws<WorkspaceStrategyFiles.SimulatedCrashException>(
            () => fixture.Files.Rename("A.cs", "B.cs", hash));
        fixture.Files.FaultSeam = null;

        // A run id request at the new path finishes the pending rename first: the settings move
        // over before anything reads or creates them, so no second id is ever minted.
        var runId = fixture.Settings.GetOrCreateId("B.cs");
        Assert.That(runId, Is.EqualTo(id), "no forked id");
        Assert.That(fixture.Settings.Read("B.cs").Id, Is.EqualTo(id));
        Assert.That(fixture.Settings.Read("A.cs").Exists, Is.False);
        Assert.That(File.Exists(fixture.RecordFile), Is.False);

        // At the old path there is no source anymore: no id, no settings file created.
        Assert.That(fixture.Settings.GetOrCreateId("A.cs"), Is.Null);
        Assert.That(fixture.Settings.Read("A.cs").Exists, Is.False);
    }

    [Test]
    public void TwoStrategiesWithEqualBytesAreNeverTreatedAsTheSameFile()
    {
        using var fixture = new Fixture();
        fixture.AddSource("A.cs", StrategyText);
        fixture.AddSource("B.cs", StrategyText); // equal bytes, different strategies
        var idA = fixture.WriteSettings("A.cs", new StrategySettingsData { Symbols = new[] { "SPY" } });
        var idB = fixture.WriteSettings("B.cs", new StrategySettingsData { Symbols = new[] { "QQQ" } });
        var hash = fixture.Workspace.Read("A.cs").SourceHash;

        // Delete A, crashing after the source reached the trash but before the settings moved.
        var calls = 0;
        fixture.Files.FaultSeam = _ => ++calls == 2
            ? throw new WorkspaceStrategyFiles.SimulatedCrashException("delete")
            : false;
        Assert.Throws<WorkspaceStrategyFiles.SimulatedCrashException>(() => fixture.Files.Delete("A.cs", hash));
        fixture.Files.FaultSeam = null;

        // A rename of the missing A onto B is a 404: equal bytes never prove identity, and B
        // keeps its own settings and id.
        Assert.Throws<EditorNotFoundException>(() => fixture.Files.Rename("A.cs", "B.cs", hash));
        Assert.That(File.ReadAllText(fixture.SourcePath("B.cs")), Is.EqualTo(StrategyText));
        Assert.That(fixture.Settings.Read("B.cs").Id, Is.EqualTo(idB), "B keeps its own id");
        Assert.That(fixture.Settings.Read("A.cs").Id, Is.EqualTo(idA), "A's settings stay at A");

        // The trash restore recovers A completely: the stranded settings are the entry's own
        // (the entry records them, its settings file is gone, the hash matches).
        var entry = fixture.Files.ListTrash().Single();
        fixture.Files.RestoreTrash(entry.Id, null);
        Assert.That(File.ReadAllText(fixture.SourcePath("A.cs")), Is.EqualTo(StrategyText));
        Assert.That(fixture.Settings.Read("A.cs").Id, Is.EqualTo(idA));
        Assert.That(fixture.Files.ListTrash(), Is.Empty);
    }

    [Test]
    public void ABrokenRenameRecordNeverBlocksTheWorkspace()
    {
        using var fixture = new Fixture();
        Directory.CreateDirectory(Path.Combine(fixture.Root, ".studio"));

        // Malformed record: set aside and reported, the operation proceeds.
        File.WriteAllText(fixture.RecordFile, "garbage{");
        _ = fixture.Workspace.ListFiles();
        Assert.That(File.Exists(fixture.RecordFile), Is.False);
        Assert.That(fixture.BrokenRecords, Has.Length.EqualTo(1));
        Assert.That(fixture.Log, Has.Some.Contains("rename"));

        // Valid shape but the state does not match: nothing is changed, the record is set aside.
        fixture.AddSource("A.cs", StrategyText);
        WorkspaceRenameRecord.Write(fixture.Workspace, "A.cs", "B.cs", new string('0', 64), null);
        _ = fixture.Workspace.ListFiles();
        Assert.That(File.Exists(fixture.RecordFile), Is.False);
        Assert.That(File.Exists(fixture.SourcePath("A.cs")), Is.True, "nothing was changed");
        Assert.That(File.Exists(fixture.SourcePath("B.cs")), Is.False);
        Assert.That(fixture.BrokenRecords, Has.Length.EqualTo(2));
        Assert.That(fixture.Log.Count, Is.GreaterThanOrEqualTo(2));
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
    public void TheEditorNewFileWriteAlsoMovesALeftOverAside()
    {
        using var fixture = new Fixture();
        fixture.MakeLeftover("B.cs", new StrategySettingsData { Symbols = new[] { "QQQ" } });
        var leftoverBytes = File.ReadAllBytes(fixture.SettingsFile("B.cs"));

        // The editor's New File action: PUT with an empty base hash creates the file.
        var created = fixture.Workspace.Write("B.cs", new SaveFileRequest("", ""));

        Assert.That(created.Text, Is.EqualTo(""));
        Assert.That(File.Exists(fixture.SourcePath("B.cs")), Is.True);
        Assert.That(fixture.Settings.Read("B.cs").Exists, Is.False, "the new file inherits nothing");
        var aside = fixture.AsideFiles();
        Assert.That(aside, Has.Length.EqualTo(1));
        Assert.That(File.ReadAllBytes(Path.Combine(fixture.Root, ".studio", "strategies", aside[0])),
            Is.EqualTo(leftoverBytes), "the leftover is preserved without loss");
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
    public void ACloneThatFailsAfterTheCreateLeavesNoHalfMadeCopyAndLosesNothing()
    {
        using var fixture = new Fixture();
        fixture.AddSource("Old.cs", StrategyText);
        var sourceId = fixture.WriteSettings("Old.cs", new StrategySettingsData { Symbols = new[] { "SPY" } });
        fixture.MakeLeftover("New.cs", new StrategySettingsData { Symbols = new[] { "QQQ" } });
        var leftoverBytes = File.ReadAllBytes(fixture.SettingsFile("New.cs"));

        // The settings copy fails after the create: the half-made copy is removed.
        fixture.Files.FaultSeam = point => point == "after-create";
        Assert.Throws<IOException>(() => fixture.Files.CloneFromWorkspace("Old.cs", "New.cs"));
        fixture.Files.FaultSeam = null;

        Assert.That(File.Exists(fixture.SourcePath("New.cs")), Is.False, "no half-made copy remains");
        var aside = fixture.AsideFiles();
        Assert.That(aside, Has.Length.EqualTo(1));
        Assert.That(File.ReadAllBytes(Path.Combine(fixture.Root, ".studio", "strategies", aside[0])),
            Is.EqualTo(leftoverBytes), "the moved-aside leftover is preserved");
        Assert.That(fixture.Settings.Read("Old.cs").Id, Is.EqualTo(sourceId), "the source is untouched");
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

        Assert.That(File.Exists(fixture.SourcePath("A.cs")), Is.False);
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
        Assert.That(File.ReadAllText(fixture.SourcePath("A.cs")), Is.EqualTo(StrategyText));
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

        // Any file at the target is a conflict while the entry holds its own source — even one
        // with equal bytes — and a different settings file sits at the target too.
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
    public void RestoreWithTheSourceInTheEntryRefusesAnyTargetFileEvenWithEqualBytes()
    {
        using var fixture = new Fixture();
        fixture.AddSource("A.cs", StrategyText);
        var id = fixture.WriteSettings("A.cs", new StrategySettingsData { Symbols = new[] { "SPY" } });
        var hash = fixture.Workspace.Read("A.cs").SourceHash;
        var entryId = fixture.Files.Delete("A.cs", hash);
        var entryDir = Path.Combine(fixture.Root, ".studio", "trash", entryId);

        // The exact same bytes back at the target: still a conflict while the entry holds its
        // own source — equal bytes do not prove identity.
        fixture.AddSource("A.cs", StrategyText);
        Assert.Throws<EditorConflictException>(() => fixture.Files.RestoreTrash(entryId, null));
        Assert.That(File.ReadAllText(fixture.SourcePath("A.cs")), Is.EqualTo(StrategyText));
        Assert.That(fixture.Files.ListTrash().Single().Id, Is.EqualTo(entryId));

        // Only an entry whose own source is already gone may accept an identical file at the
        // target: move the entry's source back by hand, then the restore completes the settings.
        File.Delete(fixture.SourcePath("A.cs"));
        File.Move(Path.Combine(entryDir, "source"), fixture.SourcePath("A.cs"));
        fixture.Files.RestoreTrash(entryId, null);
        Assert.That(fixture.Settings.Read("A.cs").Id, Is.EqualTo(id));
        Assert.That(fixture.Files.ListTrash(), Is.Empty);
    }

    [Test]
    public void RestoreWithoutSettingsOntoALeftOverMovesTheLeftoverAside()
    {
        using var fixture = new Fixture();
        fixture.AddSource("C.cs", StrategyText);
        var hash = fixture.Workspace.Read("C.cs").SourceHash;
        var entryId = fixture.Files.Delete("C.cs", hash); // no settings were ever written

        // A foreign leftover appears at the target path.
        fixture.MakeLeftover("C.cs", new StrategySettingsData { Symbols = new[] { "QQQ" } });
        var leftoverBytes = File.ReadAllBytes(fixture.SettingsFile("C.cs"));

        fixture.Files.RestoreTrash(entryId, null);

        Assert.That(File.ReadAllText(fixture.SourcePath("C.cs")), Is.EqualTo(StrategyText));
        Assert.That(fixture.Settings.Read("C.cs").Exists, Is.False, "the foreign leftover is not inherited");
        var aside = fixture.AsideFiles();
        Assert.That(aside, Has.Length.EqualTo(1));
        Assert.That(File.ReadAllBytes(Path.Combine(fixture.Root, ".studio", "strategies", aside[0])),
            Is.EqualTo(leftoverBytes), "the leftover is preserved without loss");
        Assert.That(fixture.Files.ListTrash(), Is.Empty);
    }

    [Test]
    public void RestoreUsesTheEntrySettingsOnlyWhenItsOwnFileIsGoneAndAsidesOtherLeftovers()
    {
        // The entry's settings file is still in the entry, so a hand-copied duplicate at the
        // target is a leftover: moved aside without loss, and the entry's own settings move in.
        using (var fixture = new Fixture())
        {
            fixture.AddSource("A.cs", StrategyText);
            var id = fixture.WriteSettings("A.cs", new StrategySettingsData { Symbols = new[] { "SPY" } });
            var hash = fixture.Workspace.Read("A.cs").SourceHash;
            var entryId = fixture.Files.Delete("A.cs", hash);
            var entryDir = Path.Combine(fixture.Root, ".studio", "trash", entryId);
            File.Copy(Path.Combine(entryDir, "settings"), fixture.SettingsFile("A.cs"));
            var copiedBytes = File.ReadAllBytes(fixture.SettingsFile("A.cs"));

            fixture.Files.RestoreTrash(entryId, null);

            Assert.That(fixture.Settings.Read("A.cs").Id, Is.EqualTo(id), "the entry's own settings are restored");
            var aside = fixture.AsideFiles();
            Assert.That(aside, Has.Length.EqualTo(1), "the hand-copied duplicate is moved aside");
            Assert.That(File.ReadAllBytes(Path.Combine(fixture.Root, ".studio", "strategies", aside[0])),
                Is.EqualTo(copiedBytes), "the duplicate is preserved without loss");
            Assert.That(fixture.Files.ListTrash(), Is.Empty);
        }

        // The entry's settings file is gone and the hash matches: the files in place are used.
        using (var fixture = new Fixture())
        {
            fixture.AddSource("A.cs", StrategyText);
            var id = fixture.WriteSettings("A.cs", new StrategySettingsData { Symbols = new[] { "SPY" } });
            var hash = fixture.Workspace.Read("A.cs").SourceHash;
            var entryId = fixture.Files.Delete("A.cs", hash);
            var entryDir = Path.Combine(fixture.Root, ".studio", "trash", entryId);
            File.Move(Path.Combine(entryDir, "settings"), fixture.SettingsFile("A.cs"));

            fixture.Files.RestoreTrash(entryId, null);

            Assert.That(fixture.Settings.Read("A.cs").Id, Is.EqualTo(id), "the same-hash files in place are used");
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
        Assert.That(File.Exists(fixture.SourcePath("A.cs")), Is.False);
        Assert.That(fixture.Settings.Read("A.cs").Id, Is.EqualTo(id), "settings never moved");

        fixture.Files.FaultSeam = null;
        fixture.Files.RestoreTrash(entry.Id, null);

        Assert.That(File.ReadAllText(fixture.SourcePath("A.cs")), Is.EqualTo(StrategyText));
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
        Assert.That(File.Exists(fixture.SourcePath("A.cs")), Is.True, "nothing moved");

        fixture.Files.FaultSeam = null;
        fixture.Files.RestoreTrash(entry.Id, null);
        Assert.That(File.ReadAllText(fixture.SourcePath("A.cs")), Is.EqualTo(StrategyText));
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
        Assert.That(File.ReadAllText(fixture.SourcePath("A.cs")),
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
        Assert.That(File.ReadAllText(fixture.SourcePath("sub/Restored.cs")), Is.EqualTo(StrategyText));
    }

    [Test]
    public void DeleteRequiresTheSourceHash()
    {
        using var fixture = new Fixture();
        fixture.AddSource("A.cs", StrategyText);
        Assert.Throws<EditorConflictException>(() => fixture.Files.Delete("A.cs", "deadbeef"));
        Assert.That(File.Exists(fixture.SourcePath("A.cs")), Is.True);
        Assert.That(fixture.Files.ListTrash(), Is.Empty);
    }

    [Test]
    public void CloneRenamesTheClassAndCopiesSettingsWithANewId()
    {
        using var fixture = new Fixture();
        fixture.AddSource("Old.cs", StrategyText);
        var sourceId = fixture.WriteSettings("Old.cs", new StrategySettingsData { Symbols = new[] { "SPY" } });

        var created = fixture.Files.CloneFromWorkspace("Old.cs", "NewStrategy.cs");

        var text = File.ReadAllText(fixture.SourcePath("NewStrategy.cs"));
        Assert.That(text, Does.Contain("class NewStrategy"));
        Assert.That(text, Does.Not.Contain("OldStrategy"));
        var source = fixture.Settings.Read("Old.cs");
        var copy = fixture.Settings.Read("NewStrategy.cs");
        Assert.That(copy.Exists, Is.True);
        Assert.That(copy.Id, Is.Not.EqualTo(sourceId), "the copy gets a new id");
        Assert.That(copy.Settings.Symbols, Is.EqualTo(new[] { "SPY" }));
        Assert.That(source.Id, Is.EqualTo(sourceId), "the source settings are untouched");
        Assert.That(created.SourceHash, Is.EqualTo(SourceHash.Compute(
            File.ReadAllBytes(fixture.SourcePath("NewStrategy.cs")))));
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
        Assert.That(File.Exists(fixture.SourcePath("New.cs")), Is.False,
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
    public void CloneRefusesWhenTheTargetNameCollides()
    {
        using var fixture = new Fixture();
        fixture.AddSource("Old.cs", StrategyText.Replace(
            "        public OldStrategy() { }\n",
            "        public OldStrategy() { }\n        public int NewStrategy = 1;\n"));

        Assert.Throws<EditorValidationException>(() => fixture.Files.CloneFromWorkspace("Old.cs", "NewStrategy.cs"));
        Assert.That(File.Exists(fixture.SourcePath("NewStrategy.cs")), Is.False);
    }
}
