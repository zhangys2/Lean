using NUnit.Framework;
using WLStyle.Studio.Editor;

namespace WLStyle.Studio.Tests.Editor;

/// <summary>
/// Scoped compiles (one selected file plus shared/**) and workspace run builds: fixed assembly
/// identity, portable symbols, run references beside the launcher, and the outcome mapping the
/// workspace run endpoint relies on.
/// </summary>
[TestFixture]
public class ScopedCompileTests
{
    [Test]
    public async Task ScopedCompileCopiesOnlyTheSelectedFileAndShared()
    {
        using var harness = new WorkspaceHarness();
        harness.AddSource("sub/Beta.cs", "public class Beta {}\n");
        harness.AddSource("shared/Helper.cs", "public class Helper {}\n");
        harness.AddSource("shared/deep/Deep.cs", "public class Deep {}\n");
        harness.SetFakeDotnet("exit 0");
        harness.CompileOptions.KeepBuildDirectory = true;
        var service = new CompileService(harness.Workspace, harness.CompileOptions);
        var file = harness.Workspace.Read("AlphaOne.cs");

        var result = await service.CompileAsync(new CompileRequestDto(file.SourceHash, "AlphaOne.cs"));

        Assert.That(result.Success, Is.True);
        var buildDirectory = Directory.GetDirectories(harness.BuildRoot, "studio-compile-*").Single();
        var srcDirectory = Path.Combine(buildDirectory, "src");
        var copied = Directory.GetFiles(srcDirectory, "*.cs", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(srcDirectory, path).Replace('\\', '/'))
            .OrderBy(path => path, StringComparer.Ordinal).ToArray();
        Assert.That(copied, Is.EqualTo(new[] { "AlphaOne.cs", "shared/Helper.cs", "shared/deep/Deep.cs" }));
    }

    [Test]
    public async Task ScopedCompileRejectsAMismatchedSelectedFileHashWithoutBuilding()
    {
        using var harness = new WorkspaceHarness();
        harness.AddSource("shared/Helper.cs", "public class Helper {}\n");
        var marker = Path.Combine(harness.Scratch, "dotnet-launched");
        harness.SetFakeDotnet($"touch \"{marker}\"\nexit 0");
        var service = new CompileService(harness.Workspace, harness.CompileOptions);

        var result = await service.CompileAsync(new CompileRequestDto("deadbeef", "AlphaOne.cs"));

        Assert.That(result.Success, Is.False);
        Assert.That(result.Diagnostics.Any(diagnostic => diagnostic.Code == "STUDIO001"), Is.True);
        Assert.That(File.Exists(marker), Is.False, "the child build must not start on a hash mismatch");
        Assert.That(result.SourceHash, Is.EqualTo(harness.Workspace.Read("AlphaOne.cs").SourceHash));
    }

    [Test]
    public async Task ScopedCompileIgnoresUnrelatedChangesDuringTheBuild()
    {
        using var harness = new WorkspaceHarness();
        harness.AddSource("sub/Beta.cs", "public class Beta {}\n");
        harness.AddSource("shared/Helper.cs", "public class Helper {}\n");
        harness.SetFakeDotnet("sleep 3\nexit 0");
        var service = new CompileService(harness.Workspace, harness.CompileOptions);
        var file = harness.Workspace.Read("AlphaOne.cs");

        var build = service.CompileAsync(new CompileRequestDto(file.SourceHash, "AlphaOne.cs"));
        await Task.Delay(300);
        var beta = harness.Workspace.Read("sub/Beta.cs");
        harness.Workspace.Write("sub/Beta.cs", new SaveFileRequest(beta.Text + "// changed\n", beta.SourceHash));

        var result = await build;

        Assert.That(result.Success, Is.True, "an unrelated file is not part of the scoped compile");
    }

    [Test]
    public async Task ScopedCompileDetectsASharedFileChangeDuringTheBuild()
    {
        using var harness = new WorkspaceHarness();
        harness.AddSource("sub/Beta.cs", "public class Beta {}\n");
        harness.AddSource("shared/Helper.cs", "public class Helper {}\n");
        harness.SetFakeDotnet("sleep 3\nexit 0");
        var service = new CompileService(harness.Workspace, harness.CompileOptions);
        var file = harness.Workspace.Read("AlphaOne.cs");

        var build = service.CompileAsync(new CompileRequestDto(file.SourceHash, "AlphaOne.cs"));
        await Task.Delay(300);
        var helper = harness.Workspace.Read("shared/Helper.cs");
        harness.Workspace.Write("shared/Helper.cs", new SaveFileRequest(helper.Text + "// changed\n", helper.SourceHash));

        var result = await build;

        Assert.That(result.Success, Is.False);
        Assert.That(result.Diagnostics.Any(diagnostic => diagnostic.Code == "STUDIO001"), Is.True);
    }

    [Test]
    public async Task RunBuildUsesTheFixedIdentityPortableSymbolsAndRunReferences()
    {
        using var harness = new WorkspaceHarness();
        harness.AddSource("sub/Beta.cs", "public class Beta {}\n");
        harness.AddSource("shared/Helper.cs", "public class Helper {}\n");
        var referenceDirectory = Path.Combine(harness.Scratch, "refs");
        Directory.CreateDirectory(referenceDirectory);
        var runReference = Path.Combine(referenceDirectory, "QuantConnect.Common.dll");
        File.WriteAllBytes(runReference, new byte[] { 1, 2, 3 });
        harness.CompileOptions.RunAssemblyReferences = new[] { runReference };
        // Editor references must not leak into a run build.
        harness.CompileOptions.AssemblyReferences = new[] { Path.Combine(referenceDirectory, "editor-only.dll") };
        File.WriteAllBytes(Path.Combine(referenceDirectory, "editor-only.dll"), new byte[] { 4 });
        var fixtureDll = Path.Combine(harness.Scratch, "fixture.dll");
        var fixturePdb = Path.Combine(harness.Scratch, "fixture.pdb");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "WLStyle.Studio.Editor.dll"), fixtureDll);
        File.WriteAllBytes(fixturePdb, new byte[] { 5, 6, 7 });
        harness.SetFakeDotnet(
            "PROJECT=\"$2\"\n" +
            "DIR=$(dirname \"$PROJECT\")\n" +
            "echo \"$@\" > \"$DIR/args.txt\"\n" +
            "mkdir -p \"$DIR/bin/Release\"\n" +
            $"cp \"{fixtureDll}\" \"$DIR/bin/Release/WLStyle.Workspace.Strategy.dll\"\n" +
            $"cp \"{fixturePdb}\" \"$DIR/bin/Release/WLStyle.Workspace.Strategy.pdb\"\n" +
            "exit 0");
        harness.CompileOptions.KeepBuildDirectory = true;
        var service = new CompileService(harness.Workspace, harness.CompileOptions);
        var file = harness.Workspace.Read("AlphaOne.cs");

        var result = await service.CompileWorkspaceAsync(new CompileRequestDto(file.SourceHash, "AlphaOne.cs"));

        Assert.That(result.Outcome, Is.EqualTo(WorkspaceCompileOutcome.Success));
        Assert.That(result.Assembly, Is.EqualTo(File.ReadAllBytes(fixtureDll)));
        Assert.That(result.Symbols, Is.EqualTo(File.ReadAllBytes(fixturePdb)));
        Assert.That(result.SourceHash, Is.EqualTo(file.SourceHash));
        Assert.That(result.Sources.Keys.OrderBy(key => key, StringComparer.Ordinal).ToArray(),
            Is.EqualTo(new[] { "AlphaOne.cs", "shared/Helper.cs" }));
        Assert.That(result.AggregateHash, Is.EqualTo(harness.Workspace.AggregateHash(result.Sources)));
        var buildDirectory = Directory.GetDirectories(harness.BuildRoot, "studio-compile-*").Single();
        var project = File.ReadAllText(Path.Combine(buildDirectory, "Workspace.csproj"));
        Assert.That(project, Does.Contain("<AssemblyName>WLStyle.Workspace.Strategy</AssemblyName>"));
        Assert.That(project, Does.Contain("<DebugType>portable</DebugType>"));
        Assert.That(project, Does.Contain("QuantConnect.Common"));
        Assert.That(project, Does.Not.Contain("editor-only"));
        var arguments = File.ReadAllText(Path.Combine(buildDirectory, "args.txt"));
        Assert.That(arguments, Does.Contain("-c Release"), "a run build compiles in Release");
    }

    [Test]
    public async Task RunBuildWithAMissingRunReferenceFailsBeforeBuilding()
    {
        using var harness = new WorkspaceHarness();
        var marker = Path.Combine(harness.Scratch, "dotnet-launched");
        harness.SetFakeDotnet($"touch \"{marker}\"\nexit 0");
        harness.CompileOptions.RunAssemblyReferences =
            new[] { Path.Combine(harness.Scratch, "no-such-reference.dll") };
        var service = new CompileService(harness.Workspace, harness.CompileOptions);
        var file = harness.Workspace.Read("AlphaOne.cs");

        var result = await service.CompileWorkspaceAsync(new CompileRequestDto(file.SourceHash, "AlphaOne.cs"));

        Assert.That(result.Outcome, Is.EqualTo(WorkspaceCompileOutcome.Failed));
        Assert.That(result.Diagnostics.Any(diagnostic => diagnostic.Code == "STUDIO004"), Is.True);
        Assert.That(File.Exists(marker), Is.False);
    }

    [Test]
    public async Task RunBuildWithAChangedSourceReportsSourceChanged()
    {
        using var harness = new WorkspaceHarness();
        harness.SetFakeDotnet("exit 0");
        harness.CompileOptions.RunAssemblyReferences = new[] { Path.Combine(harness.Scratch, "ref.dll") };
        File.WriteAllBytes(harness.CompileOptions.RunAssemblyReferences[0], new byte[] { 1 });
        var service = new CompileService(harness.Workspace, harness.CompileOptions);

        var result = await service.CompileWorkspaceAsync(new CompileRequestDto("deadbeef", "AlphaOne.cs"));

        Assert.That(result.Outcome, Is.EqualTo(WorkspaceCompileOutcome.SourceChanged));
        Assert.That(result.Assembly, Is.Null);
    }

    [Test]
    public async Task RunBuildCancelledMidBuildReportsCancelled()
    {
        using var harness = new WorkspaceHarness();
        harness.SetFakeDotnet("sleep 30\nexit 0");
        harness.CompileOptions.RunAssemblyReferences = new[] { Path.Combine(harness.Scratch, "ref.dll") };
        File.WriteAllBytes(harness.CompileOptions.RunAssemblyReferences[0], new byte[] { 1 });
        var service = new CompileService(harness.Workspace, harness.CompileOptions);
        var file = harness.Workspace.Read("AlphaOne.cs");
        using var cancellation = new CancellationTokenSource();

        var build = service.CompileWorkspaceAsync(new CompileRequestDto(file.SourceHash, "AlphaOne.cs"),
            cancellation.Token);
        await Task.Delay(300);
        cancellation.Cancel();
        var result = await build;

        Assert.That(result.Outcome, Is.EqualTo(WorkspaceCompileOutcome.Cancelled));
        Assert.That(result.Assembly, Is.Null);
    }

    [Test]
    public void RunBuildRequiresAPathAndASourceHash()
    {
        using var harness = new WorkspaceHarness();
        harness.SetFakeDotnet("exit 0");
        var service = new CompileService(harness.Workspace, harness.CompileOptions);
        var file = harness.Workspace.Read("AlphaOne.cs");

        Assert.ThrowsAsync<EditorValidationException>(
            () => service.CompileWorkspaceAsync(new CompileRequestDto(file.SourceHash)));
        Assert.ThrowsAsync<EditorValidationException>(
            () => service.CompileWorkspaceAsync(new CompileRequestDto(null, "AlphaOne.cs")));
    }

    [Test]
    public void RunBuildRejectsBadAndMissingPaths()
    {
        using var harness = new WorkspaceHarness();
        harness.SetFakeDotnet("exit 0");
        var service = new CompileService(harness.Workspace, harness.CompileOptions);

        Assert.ThrowsAsync<EditorPathException>(
            () => service.CompileWorkspaceAsync(new CompileRequestDto("deadbeef", "../escape.cs")));
        Assert.ThrowsAsync<EditorPathException>(
            () => service.CompileWorkspaceAsync(new CompileRequestDto("deadbeef", "/absolute.cs")));
        Assert.ThrowsAsync<EditorNotFoundException>(
            () => service.CompileWorkspaceAsync(new CompileRequestDto("deadbeef", "nope.cs")));
    }
}
