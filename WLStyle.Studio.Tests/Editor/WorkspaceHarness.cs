using WLStyle.Studio.Editor;

namespace WLStyle.Studio.Tests.Editor;

/// <summary>
/// Creates an isolated workspace under ~/tmp/lean-p5 (never /tmp) and a matching
/// compile configuration. Fixture files are copied so tests never mutate them.
/// </summary>
public sealed class WorkspaceHarness : IDisposable
{
    public WorkspaceHarness(params string[] fixtureFiles)
    {
        var scratch = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "tmp", "lean-p5", "p5-d1-tests", Guid.NewGuid().ToString("N"));
        Scratch = scratch;
        WorkspaceRoot = Path.Combine(scratch, "workspace");
        BuildRoot = Path.Combine(scratch, "build");
        Directory.CreateDirectory(WorkspaceRoot);

        foreach (var fixture in fixtureFiles.Length == 0 ? ["AlphaOne.cs"] : fixtureFiles)
        {
            var source = Path.Combine(AppContext.BaseDirectory, "Fixtures", "StrategyWorkspace", fixture);
            File.Copy(source, Path.Combine(WorkspaceRoot, fixture));
        }

        Workspace = new StrategyWorkspace(new EditorWorkspaceOptions
        {
            RootPath = WorkspaceRoot
        });

        CompileOptions = new CompileOptions
        {
            DotnetPath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "dotnet-flock.sh"),
            BuildRoot = BuildRoot,
            // Routine tests use a deterministic fake dotnet. The opt-in real-build
            // test raises this to 30 minutes to wait out the shared build lock.
            Timeout = TimeSpan.FromSeconds(30),
            MaxCpuCount = 2
        };
    }

    public string Scratch { get; }

    public string WorkspaceRoot { get; }

    public string BuildRoot { get; }

    public StrategyWorkspace Workspace { get; }

    public CompileOptions CompileOptions { get; }

    public string AddSource(string relativePath, string text)
    {
        var path = Path.Combine(WorkspaceRoot, Path.Combine(relativePath.Split('/')));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    public void UseRealFlockDotnet()
    {
        CompileOptions.DotnetPath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "dotnet-flock.sh");
        CompileOptions.Timeout = TimeSpan.FromMinutes(30);
    }

    public void SetFakeDotnet(string body)
    {
        var path = Path.Combine(Scratch, $"fake-dotnet-{Guid.NewGuid():N}.sh");
        File.WriteAllText(path, $"#!/bin/sh\n{body}\n");
#pragma warning disable CA1416 // tests run on the Linux box only
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                  UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
#pragma warning restore CA1416
        CompileOptions.DotnetPath = path;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Scratch))
            {
                Directory.Delete(Scratch, recursive: true);
            }
        }
        catch (IOException)
        {
            // Scratch cleanup is best effort.
        }
    }
}
