using System.Reflection;
using System.Text;
using NUnit.Framework;
using WLStyle.Studio.Editor;

namespace WLStyle.Studio.Tests.Editor;

[TestFixture]
public class FileApiTests
{
    [Test]
    public void ReadReturnsPathTextAndByteHash()
    {
        using var harness = new WorkspaceHarness();
        var path = Path.Combine(harness.WorkspaceRoot, "AlphaOne.cs");

        var file = harness.Workspace.Read("AlphaOne.cs");

        Assert.That(file.Path, Is.EqualTo("AlphaOne.cs"));
        Assert.That(file.Text, Does.Contain("class AlphaOne"));
        Assert.That(file.SourceHash, Is.EqualTo(SourceHash.Compute(File.ReadAllBytes(path))));
    }

    [Test]
    public void PutSavesAtomicallyAndLeavesNoTempFiles()
    {
        using var harness = new WorkspaceHarness();
        var path = Path.Combine(harness.WorkspaceRoot, "AlphaOne.cs");
        var original = harness.Workspace.Read("AlphaOne.cs");

        var saved = harness.Workspace.Write("AlphaOne.cs",
            new SaveFileRequest(original.Text + "// edited\n", original.SourceHash));

        Assert.That(saved.SourceHash, Is.Not.EqualTo(original.SourceHash));
        Assert.That(saved.SourceHash, Is.EqualTo(SourceHash.Compute(File.ReadAllBytes(path))));
        Assert.That(File.ReadAllText(path), Does.Contain("// edited"));
        Assert.That(Directory.GetFiles(harness.WorkspaceRoot, "*.tmp", SearchOption.AllDirectories), Is.Empty);
    }

    [Test]
    public void PutCreatesNewFileWithEmptyBaseHash()
    {
        using var harness = new WorkspaceHarness();
        var path = Path.Combine(harness.WorkspaceRoot, "NewStrategy.cs");

        var saved = harness.Workspace.Write("NewStrategy.cs",
            new SaveFileRequest("public class NewStrategy { }\n", string.Empty));

        Assert.That(File.Exists(path), Is.True);
        Assert.That(saved.SourceHash, Is.EqualTo(SourceHash.Compute(File.ReadAllBytes(path))));
        Assert.That(harness.Workspace.ListFiles(), Does.Contain("NewStrategy.cs"));
    }

    [Test]
    public void PutWithStaleBaseHashConflictsWithoutWriting()
    {
        using var harness = new WorkspaceHarness();
        var path = Path.Combine(harness.WorkspaceRoot, "AlphaOne.cs");
        var first = harness.Workspace.Read("AlphaOne.cs");
        File.AppendAllText(path, "// external edit\n");
        var currentHash = SourceHash.Compute(File.ReadAllBytes(path));

        var conflict = Assert.Throws<EditorConflictException>(() =>
            harness.Workspace.Write("AlphaOne.cs", new SaveFileRequest("overwritten", first.SourceHash)));

        Assert.That(conflict!.CurrentSourceHash, Is.EqualTo(currentHash));
        Assert.That(File.ReadAllText(path), Does.Contain("// external edit"));
        Assert.That(File.ReadAllText(path), Does.Contain("class AlphaOne"));
    }

    [Test]
    public void PutPreservesUtf8BomAndCrLfNewlines()
    {
        using var harness = new WorkspaceHarness();
        var path = harness.AddSource("Encoded.cs", string.Empty);
        var bom = new byte[] { 0xEF, 0xBB, 0xBF };
        var body = Encoding.UTF8.GetBytes("class Encoded\r\n{\r\n}\r\n");
        File.WriteAllBytes(path, [.. bom, .. body]);

        var file = harness.Workspace.Read("Encoded.cs");
        Assert.That(file.Text, Does.Not.Contain("\r"));

        harness.Workspace.Write("Encoded.cs", new SaveFileRequest(file.Text + "// x\n", file.SourceHash));

        var bytes = File.ReadAllBytes(path);
        Assert.That(bytes.Take(3), Is.EqualTo(bom));
        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.That(text, Does.Contain("// x\r\n"));
        Assert.That(text.Replace("\r\n", string.Empty), Does.Not.Contain("\n"));
    }

    [Test]
    public void PutPreservesLegacySingleByteEncoding()
    {
        using var harness = new WorkspaceHarness();
        var path = harness.AddSource("Legacy.cs", string.Empty);
        File.WriteAllBytes(path, [0x63, 0x6C, 0x61, 0x73, 0x73, 0x20, 0x4C, 0xE9, 0x0A]);

        var file = harness.Workspace.Read("Legacy.cs");
        var saved = harness.Workspace.Write("Legacy.cs",
            new SaveFileRequest(file.Text + "// x\n", file.SourceHash));

        var bytes = File.ReadAllBytes(path);
        Assert.That(bytes[7], Is.EqualTo(0xE9));
        Assert.That(saved.SourceHash, Is.EqualTo(SourceHash.Compute(bytes)));
    }

    [Test]
    public void PutDoesNotCreateMoreThanTheConfiguredFileCount()
    {
        using var harness = new WorkspaceHarness();
        var workspace = new StrategyWorkspace(new EditorWorkspaceOptions
        {
            RootPath = harness.WorkspaceRoot,
            MaxFiles = 1,
            MaxFileBytes = 1024
        });

        Assert.Throws<EditorValidationException>(() => workspace.Write("New.cs",
            new SaveFileRequest("new", string.Empty)));
    }

    [Test]
    public void ListFilesAllowsAggregateBytesAboveTheConfiguredLimit()
    {
        using var harness = new WorkspaceHarness();
        harness.AddSource("Beta.cs", "5678");
        File.WriteAllText(Path.Combine(harness.WorkspaceRoot, "AlphaOne.cs"), "1234");
        var workspace = WorkspaceWithAggregateLimit(harness.WorkspaceRoot, 6);

        Assert.That(workspace.ListFiles(), Is.EqualTo(new[] { "AlphaOne.cs", "Beta.cs" }));
    }

    [Test]
    public void ListFilesRejectsMoreThanTheTotalEntryBudget()
    {
        using var harness = new WorkspaceHarness();
        for (var index = 0; index < 10_001; index++)
        {
            File.WriteAllText(Path.Combine(harness.WorkspaceRoot, $"ignored-{index}.txt"), string.Empty);
        }

        Assert.Throws<EditorValidationException>(() => harness.Workspace.ListFiles());
    }

    [Test]
    public void ListFilesRejectsDirectoryDepthAboveTheBudget()
    {
        using var harness = new WorkspaceHarness();
        var directory = harness.WorkspaceRoot;
        for (var depth = 0; depth < 65; depth++)
        {
            directory = Path.Combine(directory, $"nested-{depth}");
            Directory.CreateDirectory(directory);
        }

        Assert.Throws<EditorValidationException>(() => harness.Workspace.ListFiles());
    }

    [Test]
    public void PutRejectsAggregateBytesAboveTheConfiguredLimit()
    {
        using var harness = new WorkspaceHarness();
        File.WriteAllText(Path.Combine(harness.WorkspaceRoot, "AlphaOne.cs"), "1234");
        var workspace = WorkspaceWithAggregateLimit(harness.WorkspaceRoot, 6);

        Assert.Throws<EditorValidationException>(() => workspace.Write("Beta.cs",
            new SaveFileRequest("5678", string.Empty)));
        Assert.That(File.Exists(Path.Combine(harness.WorkspaceRoot, "Beta.cs")), Is.False);
    }

    private static StrategyWorkspace WorkspaceWithAggregateLimit(string root, long bytes)
    {
        var options = new EditorWorkspaceOptions
        {
            RootPath = root,
            MaxFiles = 10,
            MaxFileBytes = 10
        };
        typeof(EditorWorkspaceOptions).GetProperty("MaxTotalBytes", BindingFlags.Instance | BindingFlags.Public)
            ?.SetValue(options, bytes);
        return new StrategyWorkspace(options);
    }
}
