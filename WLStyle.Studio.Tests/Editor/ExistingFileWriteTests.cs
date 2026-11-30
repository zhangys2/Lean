using System.Security.Cryptography;
using NUnit.Framework;
using WLStyle.Studio.Editor;

namespace WLStyle.Studio.Tests.Editor;

[TestFixture]
public sealed class ExistingFileWriteTests
{
    [Test]
    public void ExistingFileCanBeSavedWhenListingExceedsFileCount()
    {
        using var harness = new WorkspaceHarness();
        var originalPath = Path.Combine(harness.WorkspaceRoot, "AlphaOne.cs");
        File.WriteAllText(originalPath, "before\n");
        File.WriteAllText(Path.Combine(harness.WorkspaceRoot, "Other.cs"), "other\n");
        var workspace = new StrategyWorkspace(new EditorWorkspaceOptions
        {
            RootPath = harness.WorkspaceRoot,
            MaxFiles = 1,
            MaxFileBytes = 1024,
            MaxTotalBytes = 2048
        });
        var original = File.ReadAllBytes(originalPath);
        var hash = Convert.ToHexString(SHA256.HashData(original)).ToLowerInvariant();

        var saved = workspace.Write("AlphaOne.cs", new SaveFileRequest("after\n", hash));

        Assert.That(saved.Text, Is.EqualTo("after\n"));
        Assert.That(File.ReadAllText(originalPath), Is.EqualTo("after\n"));
    }
}
