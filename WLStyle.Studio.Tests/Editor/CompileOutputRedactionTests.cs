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

    [Test]
    public async Task DiagnosticMessageRedactsSharedFrameworkAndNuGetCachePaths()
    {
        using var harness = new WorkspaceHarness();
        var sharedFrameworkPath = @"C:\Program Files\dotnet\shared\Microsoft.NETCore.App\10.0.0\System.Private.CoreLib.dll";
        var windowsNuGetPath = @"C:\Users\Jane Doe\.nuget\packages\example\1.0.0\lib\net10.0\Example.dll";
        var unixNuGetPath = "/home/Jane Doe/.nuget/packages/example/1.0.0/Example.dll";
        var uncPath = @"\\server\share\packages\Example.dll";
        var message = "Shared framework '" + sharedFrameworkPath + "', Windows NuGet '" + windowsNuGetPath +
            "', Unix NuGet '" + unixNuGetPath + "', UNC '" + uncPath + "'.";
        var fakeDotnet = "PROJECT=\"$2\"\nDIR=$(dirname \"$PROJECT\")\n" +
            "printf '%s' \"$DIR/src/AlphaOne.cs(4,2): error CS0246: \"\n" +
            "printf '%s\\n' " + ShellQuote(message) + "\nexit 1";
        harness.SetFakeDotnet(fakeDotnet);

        var result = await new CompileService(harness.Workspace, harness.CompileOptions)
            .CompileAsync(new CompileRequestDto(harness.Workspace.AggregateHash()));

        var diagnostic = result.Diagnostics.Single(item => item.Code == "CS0246");
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Message, Does.Contain("System.Private.CoreLib.dll"));
            Assert.That(diagnostic.Message, Does.Contain("Example.dll"));
            Assert.That(diagnostic.Message.Contains(@"Program Files\dotnet\shared", StringComparison.Ordinal), Is.False,
                "Windows shared-framework directory was not redacted.");
            Assert.That(diagnostic.Message.Contains(@"Doe\.nuget\packages", StringComparison.Ordinal), Is.False,
                "Windows NuGet directory was not redacted.");
            Assert.That(diagnostic.Message.Contains("Doe/.nuget/packages", StringComparison.Ordinal), Is.False,
                "Unix NuGet directory was not redacted.");
            Assert.That(diagnostic.Message.Contains(@"\\server\share\packages", StringComparison.Ordinal), Is.False,
                "UNC package directory was not redacted.");
        });
    }

    [Test]
    public async Task DiagnosticMessageRedactsUnquotedSpacedPathsAndRetainsFollowingText()
    {
        using var harness = new WorkspaceHarness();
        var sharedFrameworkPath = @"C:\Program Files\dotnet\shared\Microsoft.NETCore.App\10.0.0\System.Private.CoreLib.dll";
        var windowsNuGetPath = @"C:\Users\Jane Doe\.nuget\packages\example\1.0.0\lib\net10.0\Example.dll";
        var unixNuGetPath = "/home/Jane Doe/.nuget/packages/example/1.0.0/Example.dll";
        var uncPath = @"\\server\Jane Doe\packages\Example.dll";
        var message = $"Could not copy {sharedFrameworkPath} to the build output; " +
            $"Could not copy {windowsNuGetPath} to the build output; " +
            $"Could not copy {unixNuGetPath} to the build output; " +
            $"Could not copy {uncPath} to the build output; " +
            @"error CS0006: Metadata file C:\Program Files\x\a.dll could not be found";
        var fakeDotnet = "PROJECT=\"$2\"\nDIR=$(dirname \"$PROJECT\")\n" +
            "printf '%s' \"$DIR/src/AlphaOne.cs(4,2): error CS0246: \"\n" +
            "printf '%s\\n' " + ShellQuote(message) + "\nexit 1";
        harness.SetFakeDotnet(fakeDotnet);

        var result = await new CompileService(harness.Workspace, harness.CompileOptions)
            .CompileAsync(new CompileRequestDto(harness.Workspace.AggregateHash()));

        var diagnostic = result.Diagnostics.Single(item => item.Code == "CS0246");
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Message.Contains(@"Program Files\dotnet\shared", StringComparison.Ordinal), Is.False,
                "Unquoted shared-framework path was not fully redacted.");
            Assert.That(diagnostic.Message.Contains(@"Jane Doe\.nuget\packages", StringComparison.Ordinal), Is.False,
                "Unquoted Windows NuGet path was not fully redacted.");
            Assert.That(diagnostic.Message.Contains("Jane Doe/.nuget/packages", StringComparison.Ordinal), Is.False,
                "Unquoted Unix NuGet path was not fully redacted.");
            Assert.That(diagnostic.Message.Contains(@"Jane Doe\packages", StringComparison.Ordinal), Is.False,
                "Unquoted UNC path was not fully redacted.");
            Assert.That(diagnostic.Message, Does.Contain("to the build output"));
            Assert.That(diagnostic.Message, Does.Contain("a.dll could not be found"));
        });
    }

    [Test]
    public async Task DiagnosticHttpsUrlIsPreserved()
    {
        using var harness = new WorkspaceHarness();
        var message = "Download the SDK from https://aka.ms/dotnet/download.";
        var fakeDotnet = "PROJECT=\"$2\"\nDIR=$(dirname \"$PROJECT\")\n" +
            "printf '%s' \"$DIR/src/AlphaOne.cs(4,2): error CS0246: \"\n" +
            "printf '%s\\n' " + ShellQuote(message) + "\nexit 1";
        harness.SetFakeDotnet(fakeDotnet);

        var result = await new CompileService(harness.Workspace, harness.CompileOptions)
            .CompileAsync(new CompileRequestDto(harness.Workspace.AggregateHash()));

        var diagnostic = result.Diagnostics.Single(item => item.Code == "CS0246");
        Assert.That(diagnostic.Message, Does.Contain("https://aka.ms/dotnet/download"));
    }

    [Test]
    public async Task DiagnosticMessageRedactsFileUrisAndColonAdjacentPaths()
    {
        using var harness = new WorkspaceHarness();
        var message = "Could not read file:///C:/Users/Jane/secret/file.cs; " +
            "could not read file:///home/user/secret/secret.log; " +
            @"reference error:C:\Users\Jane\secret\file.cs";
        var fakeDotnet = "PROJECT=\"$2\"\nDIR=$(dirname \"$PROJECT\")\n" +
            "printf '%s' \"$DIR/src/AlphaOne.cs(4,2): error CS0246: \"\n" +
            "printf '%s\\n' " + ShellQuote(message) + "\nexit 1";
        harness.SetFakeDotnet(fakeDotnet);

        var result = await new CompileService(harness.Workspace, harness.CompileOptions)
            .CompileAsync(new CompileRequestDto(harness.Workspace.AggregateHash()));

        var diagnostic = result.Diagnostics.Single(item => item.Code == "CS0246");
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Message, Does.Contain("file.cs"));
            Assert.That(diagnostic.Message, Does.Contain("secret.log"));
            Assert.That(diagnostic.Message, Does.Not.Contain("Users/Jane/secret"));
            Assert.That(diagnostic.Message, Does.Not.Contain("home/user/secret"));
            Assert.That(diagnostic.Message, Does.Not.Contain(@"Users\Jane\secret"));
        });
    }

    [Test]
    public async Task FallbackDiagnosticOmitsFileUriPathLines()
    {
        using var harness = new WorkspaceHarness();
        harness.SetFakeDotnet("printf '%s\\n' 'file:///home/user/secret.log' 'safe build failure'\nexit 1");

        var result = await new CompileService(harness.Workspace, harness.CompileOptions)
            .CompileAsync(new CompileRequestDto(harness.Workspace.AggregateHash()));

        var diagnostic = result.Diagnostics.Single(item => item.Code == "MSBUILD");
        Assert.That(diagnostic.Message, Does.Contain("safe build failure"));
        Assert.That(diagnostic.Message, Does.Not.Contain("secret.log"));
    }

    private static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

}
