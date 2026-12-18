using NUnit.Framework;
using WLStyle.Studio.Editor;

namespace WLStyle.Studio.Tests.Editor;

/// <summary>
/// Dot-directories (".git", ".studio") are skipped without descending when listing, snapshotting
/// or compiling, and dot-files are skipped like them, so a stray "._Foo.cs" breaks nothing. API
/// paths with a dot-segment are refused. The workspace may be a git repo whose .git would
/// otherwise hit the 10,000-entry traversal limit.
/// </summary>
[TestFixture]
public class DotDirectoryTests
{
    [Test]
    public void ListFilesSkipsDotGitWithMoreThanTenThousandEntries()
    {
        using var harness = new WorkspaceHarness();
        var git = Path.Combine(harness.WorkspaceRoot, ".git");
        Directory.CreateDirectory(Path.Combine(git, "objects"));
        for (var i = 0; i < 10_001; i++)
        {
            File.WriteAllText(Path.Combine(git, "objects", $"entry-{i:D5}"), "x");
        }
        File.WriteAllText(Path.Combine(git, "Hidden.cs"), "public class Hidden { }\n");

        var files = harness.Workspace.ListFiles();

        Assert.That(files, Is.EqualTo(new[] { "AlphaOne.cs" }));
    }

    [Test]
    public void ListFilesSkipsDotDirectoriesAtAnyDepth()
    {
        using var harness = new WorkspaceHarness();
        harness.AddSource("sub/.hidden/Inner.cs", "public class Inner { }\n");
        harness.AddSource(".studio/strategies/AlphaOne.cs.json", "{}\n");
        harness.AddSource("sub/Visible.cs", "public class Visible { }\n");

        var files = harness.Workspace.ListFiles();

        Assert.That(files, Is.EqualTo(new[] { "AlphaOne.cs", "sub/Visible.cs" }));
    }

    [Test]
    public void SnapshotExcludesDotDirectoryFiles()
    {
        using var harness = new WorkspaceHarness();
        harness.AddSource(".git/Hooked.cs", "public class Hooked { }\n");
        harness.AddSource("shared/Shared.cs", "public class Shared { }\n");

        var snapshot = harness.Workspace.Snapshot();

        Assert.That(snapshot.Keys, Is.EqualTo(new[] { "AlphaOne.cs", "shared/Shared.cs" }));
        var scoped = harness.Workspace.SnapshotScoped("AlphaOne.cs");
        Assert.That(scoped.Keys, Is.EqualTo(new[] { "AlphaOne.cs", "shared/Shared.cs" }));
    }

    [Test]
    public void DotSegmentPathsAreRefused()
    {
        using var harness = new WorkspaceHarness();
        harness.AddSource(".studio/strategies/AlphaOne.cs.json", "{}\n");

        Assert.Throws<EditorPathException>(() => harness.Workspace.Read(".studio/strategies/AlphaOne.cs.json"));
        Assert.Throws<EditorPathException>(() => harness.Workspace.Read(".git/config"));
        Assert.Throws<EditorPathException>(() => harness.Workspace.Read("sub/.hidden/Inner.cs"));
        Assert.Throws<EditorPathException>(() => harness.Workspace.ValidateSourcePath(".studio/x.cs"));
        Assert.Throws<EditorPathException>(() => harness.Workspace.Write(".studio/x.cs",
            new SaveFileRequest("public class X { }\n", string.Empty)));
        Assert.Throws<EditorPathException>(() => harness.Workspace.SnapshotScoped(".git/Hooked.cs"));
    }

    [Test]
    public void DotFilesAreSkippedInListingAndSnapshotsLikeDotFolders()
    {
        using var harness = new WorkspaceHarness();
        // A stray dot-file (an AppleDouble "._Foo.cs" from a macOS copy, or a draft created
        // outside Studio) must not break listing, snapshots, compiles, runs or creates.
        harness.AddSource(".hidden.cs", "public class HiddenFile { }\n");
        harness.AddSource("._AlphaOne.cs", "not even valid C# \u0000\u0001\n");
        harness.AddSource("sub/._Beta.cs", "garbage\n");

        var files = harness.Workspace.ListFiles();
        Assert.That(files, Is.EqualTo(new[] { "AlphaOne.cs" }));

        var snapshot = harness.Workspace.Snapshot();
        Assert.That(snapshot.Keys, Is.EqualTo(new[] { "AlphaOne.cs" }));
        var scoped = harness.Workspace.SnapshotScoped("AlphaOne.cs");
        Assert.That(scoped.Keys, Is.EqualTo(new[] { "AlphaOne.cs" }));

        // Creates and aggregate accounting ignore the dot-files too.
        var created = harness.Workspace.CreateNew("Beta.cs", "public class Beta { }\n");
        Assert.That(created.Path, Is.EqualTo("Beta.cs"));
        Assert.That(harness.Workspace.ListFiles(), Is.EqualTo(new[] { "AlphaOne.cs", "Beta.cs" }));

        // The API path of a dot-file is still refused like any dot-segment path.
        Assert.Throws<EditorPathException>(() => harness.Workspace.Read(".hidden.cs"));
        Assert.Throws<EditorPathException>(() => harness.Workspace.Read("._AlphaOne.cs"));
    }
}
