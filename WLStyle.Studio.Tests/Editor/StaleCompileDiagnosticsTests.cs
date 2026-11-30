using NUnit.Framework;
using WLStyle.Studio.Editor;

namespace WLStyle.Studio.Tests.Editor;

[TestFixture]
public sealed class StaleCompileDiagnosticsTests
{
    [Test]
    public async Task SourceChangeDiscardsDiagnosticsFromTheOldBuild()
    {
        using var harness = new WorkspaceHarness();
        harness.SetFakeDotnet("echo 'AlphaOne.cs(1,1): error CS1002: stale compiler diagnostic'\nsleep 3\nexit 0");
        var service = new CompileService(harness.Workspace, harness.CompileOptions);
        var build = service.CompileAsync(new CompileRequestDto(harness.Workspace.AggregateHash()));
        await Task.Delay(300);

        var file = harness.Workspace.Read("AlphaOne.cs");
        harness.Workspace.Write("AlphaOne.cs", new SaveFileRequest(file.Text + "// changed\n", file.SourceHash));
        var newHash = harness.Workspace.AggregateHash();
        var result = await build;

        Assert.That(result.Success, Is.False);
        Assert.That(result.SourceHash, Is.EqualTo(newHash));
        Assert.That(result.Diagnostics.Select(d => d.Code), Is.EqualTo(new[] { "STUDIO001" }));
    }
}
