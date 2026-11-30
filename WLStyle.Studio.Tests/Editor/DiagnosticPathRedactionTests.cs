using NUnit.Framework;
using WLStyle.Studio.Editor;

namespace WLStyle.Studio.Tests.Editor;

[TestFixture]
public sealed class DiagnosticPathRedactionTests
{
    [Test]
    public async Task ExternalAbsoluteDiagnosticPathIsReducedToBasename()
    {
        using var harness = new WorkspaceHarness();
        harness.SetFakeDotnet("echo '/opt/private/build/source.cs(3,4): error CS1002: ; expected'\nexit 1");

        var result = await new CompileService(harness.Workspace, harness.CompileOptions)
            .CompileAsync(new CompileRequestDto(harness.Workspace.AggregateHash()));

        var diagnostic = result.Diagnostics.Single(d => d.Code == "CS1002");
        Assert.That(diagnostic.File, Is.EqualTo("source.cs"));
    }
}
