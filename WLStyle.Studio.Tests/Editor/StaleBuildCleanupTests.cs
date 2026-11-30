using NUnit.Framework;
using WLStyle.Studio.Editor;

namespace WLStyle.Studio.Tests.Editor;

[TestFixture]
public sealed class StaleBuildCleanupTests
{
    [Test]
    public async Task StaleSymlinkIsSkippedWithoutBlockingCompile()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Ignore("The stale symlink cleanup regression is Linux-only.");
            return;
        }

        using var harness = new WorkspaceHarness();
        harness.SetFakeDotnet("exit 0");
        Directory.CreateDirectory(harness.BuildRoot);
        var target = Path.Combine(harness.Scratch, "outside-target");
        Directory.CreateDirectory(target);
        var staleLink = Path.Combine(harness.BuildRoot, "studio-compile-stale");
        Directory.CreateSymbolicLink(staleLink, target);
        Directory.SetLastWriteTimeUtc(staleLink, DateTime.UtcNow.AddDays(-2));

        var result = await new CompileService(harness.Workspace, harness.CompileOptions)
            .CompileAsync(new CompileRequestDto(harness.Workspace.AggregateHash()));

        Assert.That(result.Success, Is.True, string.Join("\n", result.Diagnostics.Select(d => d.Message)));
        Assert.That(Directory.Exists(staleLink), Is.True, "cleanup must leave the linked target untouched");
    }
}
