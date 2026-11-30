using NUnit.Framework;
using WLStyle.Studio.Editor;

namespace WLStyle.Studio.Tests.Editor;

[TestFixture]
public sealed class BuildRootGuardRegressionTests
{
    [Test]
    public async Task BuildRootConfigurationIsRejectedAndPathIsReported()
    {
        using var harness = new WorkspaceHarness();
        Directory.CreateDirectory(harness.BuildRoot);
        var configPath = Path.Combine(harness.BuildRoot, "Directory.Build.targets");
        File.WriteAllText(configPath, "<Project />");
        var marker = Path.Combine(harness.Scratch, "compiler-invoked");
        harness.SetFakeDotnet($"echo invoked > '{marker}'\nexit 0");

        var error = Assert.ThrowsAsync<EditorValidationException>(async () =>
            await new CompileService(harness.Workspace, harness.CompileOptions)
                .CompileAsync(new CompileRequestDto(harness.Workspace.AggregateHash())));

        Assert.That(error!.Message, Does.Contain(configPath));
        Assert.That(File.Exists(marker), Is.False);
    }
}
