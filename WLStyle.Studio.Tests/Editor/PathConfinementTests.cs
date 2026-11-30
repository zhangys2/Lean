using NUnit.Framework;
using WLStyle.Studio.Editor;

namespace WLStyle.Studio.Tests.Editor;

[TestFixture]
public class PathConfinementTests
{
    [Test]
    public void RejectsTraversalAndAbsolutePaths()
    {
        using var harness = new WorkspaceHarness();

        Assert.Throws<EditorPathException>(() => harness.Workspace.Read("../outside.cs"));
        Assert.Throws<EditorPathException>(() => harness.Workspace.Read("sub/../../outside.cs"));
        Assert.Throws<EditorPathException>(() => harness.Workspace.Read("/etc/passwd"));
        Assert.Throws<EditorPathException>(() => harness.Workspace.Read("AlphaOne.cs/../AlphaOne.cs"));
        Assert.Throws<EditorPathException>(() => harness.Workspace.Write("../outside.cs",
            new SaveFileRequest("x", string.Empty)));
    }

    [Test]
    public void RejectsSymlinkToFileOutsideRoot()
    {
        using var harness = new WorkspaceHarness();
        var outside = Path.Combine(harness.Scratch, "outside.cs");
        File.WriteAllText(outside, "secret");

        File.CreateSymbolicLink(Path.Combine(harness.WorkspaceRoot, "linked.cs"), outside);

        Assert.Throws<EditorPathException>(() => harness.Workspace.Read("linked.cs"));
        Assert.Throws<EditorPathException>(() => harness.Workspace.ListFiles());
    }

    [Test]
    public void RejectsSymlinkedDirectoryInsideRoot()
    {
        using var harness = new WorkspaceHarness();
        var outside = Path.Combine(harness.Scratch, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "Beta.cs"), "secret");

        Directory.CreateSymbolicLink(Path.Combine(harness.WorkspaceRoot, "linkdir"), outside);

        Assert.Throws<EditorPathException>(() => harness.Workspace.Read("linkdir/Beta.cs"));
    }

    [Test]
    public void ListFilesRejectsSymlinkedDirectoryInsteadOfSkippingIt()
    {
        using var harness = new WorkspaceHarness();
        var outside = Path.Combine(harness.Scratch, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "Beta.cs"), "outside");
        Directory.CreateSymbolicLink(Path.Combine(harness.WorkspaceRoot, "linked"), outside);

        Assert.Throws<EditorPathException>(() => harness.Workspace.ListFiles());
    }

    [Test]
    public void RejectsDirectoryComponentReplacedWithDanglingLinkAfterListing()
    {
        using var harness = new WorkspaceHarness();
        harness.AddSource("sub/Beta.cs", "inside");
        Assert.That(harness.Workspace.ListFiles(), Does.Contain("sub/Beta.cs"));

        Directory.Delete(Path.Combine(harness.WorkspaceRoot, "sub"), recursive: true);
        var outsideParent = Path.Combine(harness.Scratch, "outside");
        Directory.CreateDirectory(outsideParent);
        var missingOutside = Path.Combine(outsideParent, "anchor");
        Directory.CreateSymbolicLink(Path.Combine(harness.WorkspaceRoot, "sub"), missingOutside);

        Assert.Throws<EditorPathException>(() => harness.Workspace.Write("sub/nested/Created.cs",
            new SaveFileRequest("outside", string.Empty)));
        Assert.That(Directory.Exists(missingOutside), Is.False);
    }

    [Test]
    public void RejectsSymlinkedWorkspaceRootInsteadOfFollowingIt()
    {
        using var harness = new WorkspaceHarness();
        var outside = Path.Combine(harness.Scratch, "outside-root");
        Directory.CreateDirectory(outside);
        var linkedRoot = Path.Combine(harness.Scratch, "linked-root");
        Directory.CreateSymbolicLink(linkedRoot, outside);

        Assert.Throws<EditorPathException>(() => new StrategyWorkspace(
            new EditorWorkspaceOptions { RootPath = linkedRoot }));
    }

    [Test]
    public void RejectsDanglingSymlinkedWorkspaceRoot()
    {
        using var harness = new WorkspaceHarness();
        var missingRoot = Path.Combine(harness.Scratch, "missing-root");
        var linkedRoot = Path.Combine(harness.Scratch, "dangling-root");
        Directory.CreateSymbolicLink(linkedRoot, missingRoot);

        Assert.Throws<EditorPathException>(() => new StrategyWorkspace(
            new EditorWorkspaceOptions { RootPath = linkedRoot }));
        Assert.That(Directory.Exists(missingRoot), Is.False);
    }

    [Test]
    public void RejectsNonCsFiles()
    {
        using var harness = new WorkspaceHarness();
        File.WriteAllText(Path.Combine(harness.WorkspaceRoot, "notes.txt"), "not source");

        Assert.Throws<EditorPathException>(() => harness.Workspace.Read("notes.txt"));
        Assert.Throws<EditorPathException>(() => harness.Workspace.Write("project.csproj",
            new SaveFileRequest("<Project />", string.Empty)));
        Assert.That(harness.Workspace.ListFiles(), Is.EqualTo(new[] { "AlphaOne.cs" }));
    }

    [Test]
    public void AllowsNestedSourceFiles()
    {
        using var harness = new WorkspaceHarness();
        harness.AddSource("sub/Beta.cs", "namespace FixtureStrategies;\npublic sealed class Beta { }\n");

        var file = harness.Workspace.Read("sub/Beta.cs");

        Assert.That(file.Path, Is.EqualTo("sub/Beta.cs"));
        Assert.That(file.Text, Does.Contain("class Beta"));
        Assert.That(harness.Workspace.ListFiles(), Is.EqualTo(new[] { "AlphaOne.cs", "sub/Beta.cs" }));
    }
}
