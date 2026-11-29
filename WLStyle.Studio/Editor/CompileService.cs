using System.Diagnostics;
using System.Security;
using System.Text;

namespace WLStyle.Studio.Editor;

/// <summary>Configuration of the bounded child `dotnet build`.</summary>
public sealed class CompileOptions
{
    /// <summary>Executable path. Argument lists are always used; no shell string is built.</summary>
    public string DotnetPath { get; set; } = "dotnet";

    /// <summary>Scratch root for generated build projects. Must not be the workspace root.</summary>
    public string BuildRoot { get; set; } = string.Empty;

    public string Configuration { get; set; } = "Release";

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(90);

    public int MaxCpuCount { get; set; } = 2;

    /// <summary>Absolute paths of Lean/reference DLLs to add to the generated project.</summary>
    public IReadOnlyList<string> AssemblyReferences { get; set; } = [];

    public int MaxOutputBytes { get; set; } = 262_144;

    public bool KeepBuildDirectory { get; set; }
}

/// <summary>
/// Compiles a snapshot of the workspace in a generated project. The built
/// assembly is never loaded into Studio; only text diagnostics are returned.
/// </summary>
public sealed class CompileService(StrategyWorkspace workspace, CompileOptions options)
{
    public async Task<CompileResultDto> CompileAsync(CompileRequestDto request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(options.BuildRoot))
        {
            throw new EditorValidationException("A compile build root must be configured.");
        }

        var stopwatch = Stopwatch.StartNew();
        var snapshot = workspace.Snapshot();
        var preHash = workspace.AggregateHash(snapshot);

        if (!string.IsNullOrWhiteSpace(request.SourceHash) &&
            !SourceHash.Matches(request.SourceHash, preHash))
        {
            return StaleResult(preHash, stopwatch,
                "Requested source hash does not match the current workspace; nothing was built.");
        }

        var buildDirectory = Path.Combine(Path.GetFullPath(options.BuildRoot),
            $"studio-compile-{Guid.NewGuid():N}");
        var srcDirectory = Path.Combine(buildDirectory, "src");

        try
        {
            Directory.CreateDirectory(srcDirectory);
            foreach (var (relative, bytes) in snapshot)
            {
                var destination = Path.Combine(srcDirectory, Path.Combine(relative.Split('/')));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.WriteAllBytes(destination, bytes);
            }

            var projectPath = WriteProject(buildDirectory);
            var (exitCode, output, timedOut, cancelled) =
                await RunBuildAsync(projectPath, buildDirectory, cancellationToken);

            var postHash = workspace.AggregateHash(workspace.Snapshot());
            var diagnostics = MsbuildDiagnosticParser.Parse(output)
                .Select(d => MapDiagnostic(d, srcDirectory))
                .ToList();

            if (cancelled)
            {
                diagnostics.Add(ServiceDiagnostic("STUDIO003", "Compile was cancelled; process tree terminated."));
            }
            else if (timedOut)
            {
                diagnostics.Add(ServiceDiagnostic("STUDIO002",
                    $"Compile timed out after {options.Timeout.TotalMilliseconds:0} ms; process tree terminated."));
            }
            else if (!SourceHash.Matches(preHash, postHash))
            {
                // The workspace changed while the child was running. The output in
                // hand belongs to the older snapshot and must not be a success.
                diagnostics.Add(ServiceDiagnostic("STUDIO001",
                    "Source changed during compile; stale output discarded."));
            }

            if (exitCode != 0 && diagnostics.All(d => d.Severity != "error"))
            {
                diagnostics.Add(ServiceDiagnostic("MSBUILD",
                    $"dotnet build exited with code {exitCode}: {Tail(output)}"));
            }

            var success = exitCode == 0 && !timedOut && !cancelled &&
                          SourceHash.Matches(preHash, postHash) &&
                          diagnostics.All(d => d.Severity != "error");

            return new CompileResultDto(postHash, success, stopwatch.ElapsedMilliseconds, diagnostics);
        }
        finally
        {
            if (!options.KeepBuildDirectory)
            {
                TryDeleteDirectory(buildDirectory);
            }
        }
    }

    private string WriteProject(string buildDirectory)
    {
        var project = new StringBuilder();
        project.AppendLine("<Project Sdk=\"Microsoft.NET.Sdk\">");
        project.AppendLine("  <PropertyGroup>");
        project.AppendLine("    <TargetFramework>net10.0</TargetFramework>");
        project.AppendLine("    <ImplicitUsings>enable</ImplicitUsings>");
        project.AppendLine("    <Nullable>enable</Nullable>");
        project.AppendLine("    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>");
        project.AppendLine("    <GenerateAssemblyInfo>false</GenerateAssemblyInfo>");
        project.AppendLine("    <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>");
        project.AppendLine("  </PropertyGroup>");
        project.AppendLine("  <ItemGroup>");
        project.AppendLine("    <Compile Include=\"src/**/*.cs\" />");
        foreach (var reference in options.AssemblyReferences)
        {
            project.AppendLine($"    <Reference Include=\"{SecurityElement.Escape(Path.GetFileNameWithoutExtension(reference))}\">");
            project.AppendLine($"      <HintPath>{SecurityElement.Escape(Path.GetFullPath(reference))}</HintPath>");
            project.AppendLine("      <Private>false</Private>");
            project.AppendLine("    </Reference>");
        }

        project.AppendLine("  </ItemGroup>");
        project.AppendLine("</Project>");

        var path = Path.Combine(buildDirectory, "Workspace.csproj");
        File.WriteAllText(path, project.ToString(), new UTF8Encoding(false));
        return path;
    }

    private async Task<(int ExitCode, string Output, bool TimedOut, bool Cancelled)> RunBuildAsync(
        string projectPath, string workingDirectory, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo
        {
            FileName = options.DotnetPath,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        start.ArgumentList.Add("build");
        start.ArgumentList.Add(projectPath);
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(options.Configuration);
        start.ArgumentList.Add("--nologo");
        start.ArgumentList.Add("-v:q");
        start.ArgumentList.Add($"--maxcpucount:{Math.Max(1, options.MaxCpuCount)}");
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_NOLOGO"] = "1";
        start.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";

        using var process = new Process { StartInfo = start };
        var capture = new BoundedCapture(options.MaxOutputBytes);
        process.OutputDataReceived += (_, e) => capture.Append(e.Data);
        process.ErrorDataReceived += (_, e) => capture.Append(e.Data);

        if (!process.Start())
        {
            throw new EditorValidationException($"Unable to start '{options.DotnetPath}'.");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeout = new CancellationTokenSource(options.Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        var timedOut = false;
        var cancelled = false;

        try
        {
            await process.WaitForExitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            timedOut = true;
            KillTree(process);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            KillTree(process);
        }

        // Ensure async readers are drained before the buffers are read.
        process.WaitForExit();
        return (process.ExitCode, capture.ToString(), timedOut, cancelled);
    }

    private static void KillTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Already exited between the check and the kill.
        }
        catch (NotSupportedException)
        {
            // Some platforms lack tree kill; best effort with the root process.
            try { process.Kill(); } catch (InvalidOperationException) { }
        }
    }

    private static CompileDiagnosticDto MapDiagnostic(CompileDiagnosticDto diagnostic, string srcDirectory)
    {
        if (string.IsNullOrEmpty(diagnostic.File) || !Path.IsPathRooted(diagnostic.File))
        {
            return diagnostic;
        }

        var prefix = Path.TrimEndingDirectorySeparator(srcDirectory) + Path.DirectorySeparatorChar;
        if (!diagnostic.File.StartsWith(prefix, StringComparison.Ordinal))
        {
            return diagnostic;
        }

        var relative = Path.GetRelativePath(srcDirectory, diagnostic.File).Replace('\\', '/');
        return diagnostic with { File = relative };
    }

    private CompileResultDto StaleResult(string currentHash, Stopwatch stopwatch, string message) =>
        new(currentHash, false, stopwatch.ElapsedMilliseconds,
            [ServiceDiagnostic("STUDIO001", message)]);

    private static CompileDiagnosticDto ServiceDiagnostic(string code, string message) =>
        new(string.Empty, 0, 0, 0, 0, "error", code, message);

    private static string Tail(string output)
    {
        const int limit = 400;
        var trimmed = output.Trim();
        return trimmed.Length <= limit ? trimmed : trimmed[^limit..];
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
            // Scratch is under the configured build root; leave it for manual cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // Same.
        }
    }

    private sealed class BoundedCapture(int limit)
    {
        private readonly StringBuilder _builder = new();
        private int _length;

        public void Append(string? line)
        {
            if (line is null || _length >= limit)
            {
                return;
            }

            var remaining = limit - _length;
            var text = line.Length <= remaining ? line : line[..remaining];
            _builder.Append(text).Append('\n');
            _length += text.Length + 1;
        }

        public override string ToString() => _builder.ToString();
    }
}
