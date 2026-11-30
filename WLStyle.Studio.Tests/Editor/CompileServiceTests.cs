using System.Diagnostics;
using NUnit.Framework;
using WLStyle.Studio.Editor;

namespace WLStyle.Studio.Tests.Editor;

[TestFixture]
public class CompileServiceTests
{
    [Test]
    public async Task SuccessReportsCurrentSourceHashAndNoDiagnostics()
    {
        using var harness = new WorkspaceHarness();
        harness.SetFakeDotnet("echo 'Build succeeded.'\nexit 0");
        var service = new CompileService(harness.Workspace, harness.CompileOptions);
        var request = new CompileRequestDto(harness.Workspace.AggregateHash());

        var result = await service.CompileAsync(request);

        Assert.That(result.Success, Is.True);
        Assert.That(result.Diagnostics, Is.Empty);
        Assert.That(result.SourceHash, Is.EqualTo(harness.Workspace.AggregateHash()));
        Assert.That(result.DurationMs, Is.GreaterThanOrEqualTo(0));
    }

    [Test]
    public async Task SyntaxErrorHasFileLineColumnAndSeverity()
    {
        using var harness = new WorkspaceHarness("SyntaxError.cs");
        // Exact format captured from a real `dotnet build` of the fixture on this
        // box: SyntaxError.cs(7,17): error CS1002: ; expected. The repeated line
        // mirrors the MSBuild summary and exercises diagnostic deduplication.
        harness.SetFakeDotnet(
            "PROJECT=\"$2\"\n" +
            "DIR=$(dirname \"$PROJECT\")\n" +
            "echo \"$DIR/src/SyntaxError.cs(7,17): error CS1002: ; expected [$PROJECT]\"\n" +
            "echo \"$DIR/src/SyntaxError.cs(7,17): error CS1002: ; expected [$PROJECT]\"\n" +
            "echo 'Build FAILED.'\n" +
            "exit 1");
        var service = new CompileService(harness.Workspace, harness.CompileOptions);

        var result = await service.CompileAsync(new CompileRequestDto(harness.Workspace.AggregateHash()));

        Assert.That(result.Success, Is.False);
        var error = result.Diagnostics.Single(d => d.Code == "CS1002");
        Assert.That(error.File, Is.EqualTo("SyntaxError.cs"));
        Assert.That(error.Line, Is.EqualTo(7));
        Assert.That(error.Column, Is.EqualTo(17));
        Assert.That(error.EndLine, Is.EqualTo(7));
        Assert.That(error.Severity, Is.EqualTo("error"));
        Assert.That(error.Message, Does.Contain(";"));
    }

    [Test]
    public async Task MismatchedRequestHashIsRejectedWithoutReportingSuccess()
    {
        using var harness = new WorkspaceHarness();
        var service = new CompileService(harness.Workspace, harness.CompileOptions);
        harness.SetFakeDotnet("exit 0");

        var result = await service.CompileAsync(new CompileRequestDto("deadbeef"));

        Assert.That(result.Success, Is.False);
        Assert.That(result.Diagnostics.Any(d => d.Code == "STUDIO001"), Is.True);
        Assert.That(result.SourceHash, Is.EqualTo(harness.Workspace.AggregateHash()));
    }

    [Test]
    public async Task SourceChangeDuringBuildIsRejectedAsStale()
    {
        using var harness = new WorkspaceHarness();
        harness.SetFakeDotnet("sleep 3\nexit 0");
        var service = new CompileService(harness.Workspace, harness.CompileOptions);

        var build = service.CompileAsync(new CompileRequestDto(harness.Workspace.AggregateHash()));
        await Task.Delay(300);

        var file = harness.Workspace.Read("AlphaOne.cs");
        harness.Workspace.Write("AlphaOne.cs", new SaveFileRequest(file.Text + "// changed\n", file.SourceHash));
        var newHash = harness.Workspace.AggregateHash();

        var result = await build;
        Assert.That(result.Success, Is.False);
        Assert.That(result.Diagnostics.Any(d => d.Code == "STUDIO001"), Is.True);
        Assert.That(result.SourceHash, Is.EqualTo(newHash));
    }

    [Test]
    public async Task TimeoutKillsTheProcessTreeAndReturnsFailure()
    {
        using var harness = new WorkspaceHarness();
        harness.SetFakeDotnet("sleep 60 &\nwait\n");
        harness.CompileOptions.Timeout = TimeSpan.FromSeconds(1);
        var service = new CompileService(harness.Workspace, harness.CompileOptions);

        var stopwatch = Stopwatch.StartNew();
        var result = await service.CompileAsync(new CompileRequestDto(harness.Workspace.AggregateHash()));
        stopwatch.Stop();

        Assert.That(result.Success, Is.False);
        Assert.That(result.Diagnostics.Any(d => d.Code == "STUDIO002"), Is.True);
        Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(8)));
    }

    [Test]
    public async Task CompileHashTracksEditedSourceForRunLinkage()
    {
        using var harness = new WorkspaceHarness();
        harness.SetFakeDotnet("exit 0");
        var service = new CompileService(harness.Workspace, harness.CompileOptions);

        var first = await service.CompileAsync(new CompileRequestDto(harness.Workspace.AggregateHash()));
        var file = harness.Workspace.Read("AlphaOne.cs");
        harness.Workspace.Write("AlphaOne.cs", new SaveFileRequest(file.Text + "// v2\n", file.SourceHash));
        var second = await service.CompileAsync(new CompileRequestDto(harness.Workspace.AggregateHash()));

        Assert.That(first.Success && second.Success, Is.True);
        Assert.That(second.SourceHash, Is.Not.EqualTo(first.SourceHash));
        Assert.That(second.SourceHash, Is.EqualTo(harness.Workspace.AggregateHash()));
    }

    // CI excludes Studio/Editor suites because of the Actions budget; run this real SDK build only under the locked local wrapper.
    [Test, Explicit("Run only inside the prescribed locked build/test command")]
    public async Task RealDotnetBuildProducesSuccessAndLocationDiagnostics()
    {
        using var valid = new WorkspaceHarness();
        valid.UseRealDotnet();
        var ok = await new CompileService(valid.Workspace, valid.CompileOptions)
            .CompileAsync(new CompileRequestDto(valid.Workspace.AggregateHash()));
        Assert.Multiple(() =>
        {
            Assert.That(ok.Success, Is.True);
            Assert.That(ok.Diagnostics, Is.Empty);
        });

        using var broken = new WorkspaceHarness("SyntaxError.cs");
        broken.UseRealDotnet();
        var bad = await new CompileService(broken.Workspace, broken.CompileOptions)
            .CompileAsync(new CompileRequestDto(broken.Workspace.AggregateHash()));
        var error = bad.Diagnostics.Single(d => d.Code == "CS1002");
        Assert.Multiple(() =>
        {
            Assert.That(bad.Success, Is.False);
            Assert.That(error.File, Is.EqualTo("SyntaxError.cs"));
            Assert.That(error.Line, Is.EqualTo(7));
            Assert.That(error.Column, Is.EqualTo(17));
        });
    }
}
