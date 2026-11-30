using NUnit.Framework;
using WLStyle.Studio.Editor;

namespace WLStyle.Studio.Tests.Editor;

[TestFixture]
public sealed class CompileOutputRedactionTests
{
    [Test]
    public async Task DiagnosticMessageOmitsBuildAndReferenceDirectories()
    {
        using var harness = new WorkspaceHarness();
        var referenceDirectory = Path.Combine(harness.Scratch, "private-reference");
        Directory.CreateDirectory(referenceDirectory);
        var reference = Path.Combine(referenceDirectory, "QuantConnect.Algorithm.dll");
        File.WriteAllBytes(reference, []);
        harness.CompileOptions.AssemblyReferences = [reference];
        harness.SetFakeDotnet($"echo \"$(pwd)/src/AlphaOne.cs(2,4): error CS0006: Metadata file '{reference}' could not be found\"\nexit 1");

        var result = await new CompileService(harness.Workspace, harness.CompileOptions)
            .CompileAsync(new CompileRequestDto(harness.Workspace.AggregateHash()));

        var diagnostic = result.Diagnostics.Single(item => item.Code == "CS0006");
        Assert.That(diagnostic.Message, Does.Contain("QuantConnect.Algorithm.dll"));
        Assert.That(diagnostic.Message, Does.Not.Contain(harness.BuildRoot));
        Assert.That(diagnostic.Message, Does.Not.Contain(referenceDirectory));
    }

    [Test]
    public async Task FallbackDiagnosticOmitsRawLinesContainingAbsolutePaths()
    {
        using var harness = new WorkspaceHarness();
        harness.SetFakeDotnet("printf '%s\\n' '/private/build/agent/trace.log' 'safe build failure'\nexit 1");

        var result = await new CompileService(harness.Workspace, harness.CompileOptions)
            .CompileAsync(new CompileRequestDto(harness.Workspace.AggregateHash()));

        var diagnostic = result.Diagnostics.Single(item => item.Code == "MSBUILD");
        Assert.That(diagnostic.Message, Does.Contain("safe build failure"));
        Assert.That(diagnostic.Message, Does.Not.Contain("/private/build/agent/trace.log"));
    }
}
