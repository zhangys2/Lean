using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;

namespace WLStyle.Studio.Editor;

/// <summary>Configuration of the bounded child `dotnet build`.</summary>
public sealed class CompileOptions
{
    public string DotnetPath { get; set; } = "dotnet";
    public string BuildRoot { get; set; } = string.Empty;
    public string Configuration { get; set; } = "Release";
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(90);
    public int MaxCpuCount { get; set; } = 2;
    public IReadOnlyList<string> AssemblyReferences { get; set; } = [];
    /// <summary>
    /// References for a workspace run build: the assemblies beside the configured launcher, so the
    /// build compiles against the exact engine identities that will run it.
    /// </summary>
    public IReadOnlyList<string> RunAssemblyReferences { get; set; } = [];
    public int MaxOutputBytes { get; set; } = 262_144;
    public bool KeepBuildDirectory { get; set; }
}

/// <summary>
/// Compiles a workspace snapshot without loading or executing the output in
/// Studio. The process runs with the Studio user's OS permissions; this is not
/// an OS sandbox.
/// </summary>
public sealed class CompileService(StrategyWorkspace workspace, CompileOptions options)
{
    private static readonly TimeSpan StaleBuildAge = TimeSpan.FromHours(24);
    private static readonly TimeSpan KillWait = TimeSpan.FromSeconds(3);
    private static readonly Regex AbsolutePathPattern = new(
        @"(?<![A-Za-z0-9])(?:(?<quote>['""])(?<quotedPath>(?:[A-Za-z]:[\\/]|\\\\|/)[^'""<>\r\n]+)\k<quote>|(?<fileUriPath>(?i:file:///)(?:[A-Za-z]:[\\/])?[^\s""'<>]+(?:\s+(?=[^\s""'<>]*[\\/])[^\s""'<>]+)*)|(?<unquotedPath>(?:[A-Za-z]:[\\/]|\\\\|(?<![:/])/)[^\s""'<>]+(?:\s+(?=[^\s""'<>]*[\\/])[^\s""'<>]+)*))",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private readonly SemaphoreSlim _compileGate = new(1, 1);

    /// <summary>True while a compile holds the gate; strategy file moves and deletes are refused then.</summary>
    public bool IsBusy => _compileGate.CurrentCount == 0;

    /// <summary>
    /// The assembly paths a workspace run build references (beside the configured launcher). The
    /// semantic source analysis (<see cref="StrategySemantics"/>) binds against the same set plus
    /// the .NET reference set, so what the analysis reads is what the run compiles against.
    /// </summary>
    public IReadOnlyList<string> RunAssemblyReferences => options.RunAssemblyReferences;

    /// <summary>
    /// The build configuration the editor compiles with; the semantic source analysis parses with
    /// the preprocessor symbols the SDK defines for it (see <see cref="StrategySemantics.ParseOptionsFor"/>).
    /// </summary>
    public string Configuration => options.Configuration;

    public async Task<CompileResultDto> CompileAsync(CompileRequestDto request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await _compileGate.WaitAsync(0, cancellationToken))
        {
            throw new EditorCompileBusyException("Another editor compile is already running.");
        }

        try
        {
            return await CompileExclusiveAsync(request, cancellationToken);
        }
        finally
        {
            _compileGate.Release();
        }
    }

    /// <summary>
    /// Compiles one workspace file plus shared/** as a run build: references beside the configured
    /// launcher, the fixed <see cref="WorkspaceBuildIdentity"/> assembly name, a portable pdb, and
    /// the built bytes returned to the caller. The output is never loaded or executed here. When
    /// the selected file (or any compiled shared file) changes before or during the build, the
    /// outcome is <see cref="WorkspaceCompileOutcome.SourceChanged"/> and no bytes are kept.
    /// </summary>
    public async Task<WorkspaceCompileResult> CompileWorkspaceAsync(CompileRequestDto request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Path))
        {
            throw new EditorValidationException("A workspace path is required for a run build.");
        }
        if (string.IsNullOrWhiteSpace(request.SourceHash))
        {
            throw new EditorValidationException("A source hash is required for a run build.");
        }
        // Path errors are client errors and surface before any server-configuration check.
        workspace.ValidateSourcePath(request.Path);
        if (options.RunAssemblyReferences.Count == 0)
        {
            throw new EditorValidationException("No run assembly references are configured.");
        }
        if (!await _compileGate.WaitAsync(0, cancellationToken))
        {
            throw new EditorCompileBusyException("Another editor compile is already running.");
        }

        try
        {
            return await CompileWorkspaceExclusiveAsync(request, cancellationToken);
        }
        finally
        {
            _compileGate.Release();
        }
    }

    private async Task<WorkspaceCompileResult> CompileWorkspaceExclusiveAsync(CompileRequestDto request,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var snapshot = workspace.SnapshotScoped(request.Path);
        var scope = new CoreScope(snapshot, request.Path, request.SourceHash,
            options.RunAssemblyReferences, WorkspaceBuildIdentity.Configuration,
            WorkspaceBuildIdentity.AssemblyName, true);
        var core = await RunCoreAsync(scope, stopwatch, cancellationToken);
        var outcome = core.Stale ? WorkspaceCompileOutcome.SourceChanged
            : core.Cancelled ? WorkspaceCompileOutcome.Cancelled
            : core.Success ? WorkspaceCompileOutcome.Success
            : WorkspaceCompileOutcome.Failed;
        return new WorkspaceCompileResult(outcome, core.CurrentHash, core.ScopeAggregate,
            stopwatch.ElapsedMilliseconds, core.Diagnostics,
            outcome == WorkspaceCompileOutcome.Success ? core.Snapshot : null,
            core.Assembly, core.Symbols, core.TypeDeclarations);
    }

    /// <summary>One compile's scope: what is compiled, checked against, and referenced.</summary>
    private sealed record CoreScope(
        IReadOnlyDictionary<string, byte[]> Snapshot,
        string SelectedPath,            // null: whole-workspace compile (aggregate hash semantics)
        string RequestHash,             // null: no pre-compile hash check
        IReadOnlyList<string> References,
        string Configuration,
        string AssemblyName,            // null: generated project default
        bool CaptureOutput);

    /// <summary>The shared core outcome; mapping to wire shapes happens in the callers.</summary>
    private sealed record CoreResult(
        bool Stale, string StaleMessage,
        bool Cancelled, bool TimedOut, bool Success,
        string CurrentHash,             // aggregate (whole workspace) or selected-file hash
        string ScopeAggregate,          // aggregate over exactly the compiled snapshot
        IReadOnlyList<CompileDiagnosticDto> Diagnostics,
        IReadOnlyDictionary<string, byte[]> Snapshot,
        byte[] Assembly, byte[] Symbols,
        IReadOnlyDictionary<string, IReadOnlyList<string>> TypeDeclarations = null);

    private async Task<CompileResultDto> CompileExclusiveAsync(CompileRequestDto request, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        CoreScope scope;
        if (!string.IsNullOrWhiteSpace(request.Path))
        {
            var snapshot = workspace.SnapshotScoped(request.Path);
            scope = new CoreScope(snapshot, request.Path, request.SourceHash,
                options.AssemblyReferences, options.Configuration, null, false);
        }
        else
        {
            var snapshot = workspace.Snapshot();
            scope = new CoreScope(snapshot, null, request.SourceHash,
                options.AssemblyReferences, options.Configuration, null, false);
        }
        var core = await RunCoreAsync(scope, stopwatch, cancellationToken);
        if (core.Stale)
        {
            return StaleResult(core.CurrentHash, stopwatch, core.StaleMessage);
        }
        return new CompileResultDto(core.CurrentHash, core.Success, stopwatch.ElapsedMilliseconds, core.Diagnostics);
    }

    private async Task<CoreResult> RunCoreAsync(CoreScope scope, Stopwatch stopwatch, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.BuildRoot))
        {
            throw new EditorValidationException("A compile build root must be configured.");
        }

        var buildRoot = BuildRootGuard.Validate(options.BuildRoot);
        EnsureNoReparsePoints(buildRoot, allowMissing: true);
        WorkspaceFileSystem.CreateDirectory(buildRoot);
        EnsureNoReparsePoints(buildRoot, allowMissing: false);
        RemoveStaleBuildDirectories(buildRoot);

        var snapshot = scope.Snapshot;
        var preAggregate = workspace.AggregateHash(snapshot);
        var preFileHash = scope.SelectedPath != null && snapshot.TryGetValue(scope.SelectedPath, out var selectedBytes)
            ? SourceHash.Compute(selectedBytes)
            : null;
        var preHash = scope.SelectedPath != null ? preFileHash : preAggregate;
        if (!string.IsNullOrWhiteSpace(scope.RequestHash) && !SourceHash.Matches(scope.RequestHash, preHash))
        {
            return new CoreResult(Stale: true,
                "Requested source hash does not match the current workspace; nothing was built.",
                Cancelled: false, TimedOut: false, Success: false,
                CurrentHash: preHash, ScopeAggregate: preAggregate,
                Diagnostics: new[] { ServiceDiagnostic("STUDIO001",
                    "Requested source hash does not match the current workspace; nothing was built.") },
                Snapshot: snapshot, Assembly: null, Symbols: null);
        }

        var missingReference = scope.References.FirstOrDefault(reference => !File.Exists(reference));
        if (missingReference is not null)
        {
            return new CoreResult(Stale: false, StaleMessage: null,
                Cancelled: false, TimedOut: false, Success: false,
                CurrentHash: preHash, ScopeAggregate: preAggregate,
                Diagnostics: new[] { ServiceDiagnostic("STUDIO004",
                    $"Lean {scope.Configuration} configuration is missing reference {Path.GetFileName(missingReference)}.") },
                Snapshot: snapshot, Assembly: null, Symbols: null);
        }

        var buildDirectory = Path.Combine(buildRoot, $"studio-compile-{Guid.NewGuid():N}");
        var srcDirectory = Path.Combine(buildDirectory, "src");
        try
        {
            EnsureNoReparsePoints(buildDirectory, allowMissing: true);
            WorkspaceFileSystem.CreateDirectory(srcDirectory);
            EnsureNoReparsePoints(srcDirectory, allowMissing: false);
            foreach (var (relative, bytes) in snapshot)
            {
                var destination = Path.Combine(srcDirectory, Path.Combine(relative.Split('/')));
                var parent = Path.GetDirectoryName(destination)!;
                EnsureNoReparsePoints(parent, allowMissing: true);
                WorkspaceFileSystem.CreateDirectory(parent);
                EnsureNoReparsePoints(parent, allowMissing: false);
                EnsureNoReparsePoints(destination, allowMissing: true);
                using var stream = WorkspaceFileSystem.CreateNewWrite(destination);
                stream.Write(bytes);
            }

            var projectPath = WriteProject(buildDirectory, scope.References, scope.AssemblyName, scope.CaptureOutput);
            var nugetConfig = WriteNuGetConfig(buildDirectory);
            var (exitCode, output, timedOut, cancelled) =
                await RunBuildAsync(projectPath, nugetConfig, BuildRootGuard.Validate(buildDirectory),
                    scope.Configuration, cancellationToken);

            string postAggregate;
            string postHash;
            if (scope.SelectedPath == null)
            {
                postAggregate = workspace.AggregateHash(workspace.Snapshot());
                postHash = postAggregate;
            }
            else
            {
                IReadOnlyDictionary<string, byte[]> postSnapshot;
                try
                {
                    postSnapshot = workspace.SnapshotScoped(scope.SelectedPath);
                }
                catch (Exception exception) when (exception is EditorNotFoundException or EditorPathException)
                {
                    // The selected file vanished or became invalid mid-build: the source changed.
                    return StaleCore(preHash, preAggregate, snapshot, stopwatch,
                        "Source changed during compile; stale output discarded.");
                }
                postAggregate = workspace.AggregateHash(postSnapshot);
                postHash = postSnapshot.TryGetValue(scope.SelectedPath, out var postBytes)
                    ? SourceHash.Compute(postBytes)
                    : preFileHash;
            }
            if (!SourceHash.Matches(preAggregate, postAggregate))
            {
                return StaleCore(postHash, preAggregate, snapshot, stopwatch,
                    "Source changed during compile; stale output discarded.");
            }

            var diagnostics = MsbuildDiagnosticParser.Parse(output)
                .Select(d => MapDiagnostic(d, srcDirectory, buildDirectory, scope.References))
                .ToList();
            if (cancelled)
            {
                diagnostics.Add(ServiceDiagnostic("STUDIO003", "Compile was cancelled; process group terminated."));
            }
            else if (timedOut)
            {
                diagnostics.Add(ServiceDiagnostic("STUDIO002",
                    $"Compile timed out after {options.Timeout.TotalMilliseconds:0} ms; process group terminated."));
            }

            if (exitCode != 0 && diagnostics.All(d => d.Severity != "error"))
            {
                diagnostics.Add(ServiceDiagnostic("MSBUILD",
                    $"dotnet build exited with code {exitCode}: {TailWithoutAbsolutePathLines(output)}"));
            }

            var success = exitCode == 0 && !timedOut && !cancelled &&
                          diagnostics.All(d => d.Severity != "error");
            byte[] assembly = null;
            byte[] symbols = null;
            IReadOnlyDictionary<string, IReadOnlyList<string>> typeDeclarations = null;
            if (success && scope.CaptureOutput)
            {
                var outputDirectory = Path.Combine(buildDirectory, "bin", scope.Configuration);
                var assemblyPath = Path.Combine(outputDirectory, scope.AssemblyName + ".dll");
                var symbolsPath = Path.Combine(outputDirectory, scope.AssemblyName + ".pdb");
                if (!File.Exists(assemblyPath) || !File.Exists(symbolsPath))
                {
                    diagnostics.Add(ServiceDiagnostic("STUDIO007",
                        "The compile produced no loadable assembly and portable symbols."));
                    success = false;
                }
                else
                {
                    assembly = File.ReadAllBytes(assemblyPath);
                    symbols = File.ReadAllBytes(symbolsPath);
                    typeDeclarations = ReadTypeDeclarations(assembly, symbols, srcDirectory);
                }
            }
            return new CoreResult(Stale: false, StaleMessage: null,
                Cancelled: cancelled, TimedOut: timedOut, Success: success,
                CurrentHash: postHash, ScopeAggregate: preAggregate,
                Diagnostics: diagnostics, Snapshot: snapshot, Assembly: assembly, Symbols: symbols,
                TypeDeclarations: typeDeclarations);
        }
        finally
        {
            if (!options.KeepBuildDirectory)
            {
                TryDeleteDirectory(buildDirectory);
            }
        }
    }

    private static CoreResult StaleCore(string currentHash, string scopeAggregate,
        IReadOnlyDictionary<string, byte[]> snapshot, Stopwatch stopwatch, string message) =>
        new(Stale: true, StaleMessage: message,
            Cancelled: false, TimedOut: false, Success: false,
            CurrentHash: currentHash, ScopeAggregate: scopeAggregate,
            Diagnostics: new[] { ServiceDiagnostic("STUDIO001", message) },
            Snapshot: snapshot, Assembly: null, Symbols: null);

    /// <summary>
    /// Maps each compiled type to the workspace-relative files that declare it, read from the
    /// build's portable pdb while the build directory still exists. Null when the symbols cannot
    /// be read; the run admission fails closed on that. Documents outside the compiled source
    /// tree are dropped.
    /// </summary>
    private static IReadOnlyDictionary<string, IReadOnlyList<string>> ReadTypeDeclarations(
        byte[] assembly, byte[] symbols, string srcDirectory)
    {
        var documents = TypeDeclarationReader.ReadTypeDeclarationDocuments(assembly, symbols);
        if (documents == null)
        {
            return null;
        }
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var (typeName, names) in documents)
        {
            var relative = new List<string>();
            foreach (var name in names)
            {
                string path;
                try
                {
                    path = Path.GetRelativePath(srcDirectory, Path.GetFullPath(name));
                }
                catch (Exception exception) when (exception is ArgumentException or IOException)
                {
                    continue;
                }
                if (path.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(path))
                {
                    continue;
                }
                relative.Add(path.Replace('\\', '/'));
            }
            result[typeName] = relative;
        }
        return result;
    }

    private string WriteProject(string buildDirectory, IReadOnlyList<string> references,
        string assemblyName, bool portableSymbols)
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
        project.AppendLine("    <ImportDirectoryBuildProps>false</ImportDirectoryBuildProps>");
        project.AppendLine("    <ImportDirectoryBuildTargets>false</ImportDirectoryBuildTargets>");
        project.AppendLine("    <ImportDirectoryPackagesProps>false</ImportDirectoryPackagesProps>");
        project.AppendLine("    <NuGetAudit>false</NuGetAudit>");
        if (assemblyName != null)
        {
            project.AppendLine($"    <AssemblyName>{SecurityElement.Escape(assemblyName)}</AssemblyName>");
        }
        if (portableSymbols)
        {
            project.AppendLine("    <DebugType>portable</DebugType>");
        }
        project.AppendLine("  </PropertyGroup>");
        project.AppendLine("  <ItemGroup>");
        project.AppendLine("    <Compile Include=\"src/**/*.cs\" />");
        foreach (var reference in references)
        {
            project.AppendLine($"    <Reference Include=\"{SecurityElement.Escape(Path.GetFileNameWithoutExtension(reference))}\">");
            project.AppendLine($"      <HintPath>{SecurityElement.Escape(Path.GetFullPath(reference))}</HintPath>");
            project.AppendLine("      <Private>false</Private>");
            project.AppendLine("    </Reference>");
        }

        project.AppendLine("  </ItemGroup>");
        project.AppendLine("</Project>");
        var path = Path.Combine(buildDirectory, "Workspace.csproj");
        EnsureNoReparsePoints(path, allowMissing: true);
        using var stream = WorkspaceFileSystem.CreateNewWrite(path);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(project.ToString());
        return path;
    }

    private static string WriteNuGetConfig(string buildDirectory)
    {
        var path = Path.Combine(buildDirectory, "NuGet.Config");
        const string content = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
                               "<configuration><packageSources><clear /></packageSources></configuration>\n";
        EnsureNoReparsePoints(path, allowMissing: true);
        using var stream = WorkspaceFileSystem.CreateNewWrite(path);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(content);
        return path;
    }

    private async Task<(int ExitCode, string Output, bool TimedOut, bool Cancelled)> RunBuildAsync(
        string projectPath, string nugetConfig, string workingDirectory, string configuration,
        CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (OperatingSystem.IsLinux())
        {
            const string setsid = "/usr/bin/setsid";
            if (!File.Exists(setsid))
            {
                throw new EditorValidationException("Linux compile requires setsid for process-group isolation.");
            }

            start.FileName = setsid;
            start.ArgumentList.Add("--");
            start.ArgumentList.Add(options.DotnetPath);
        }
        else
        {
            start.FileName = options.DotnetPath;
        }

        start.ArgumentList.Add("build");
        start.ArgumentList.Add(projectPath);
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(configuration);
        start.ArgumentList.Add("--nologo");
        start.ArgumentList.Add("-v:q");
        start.ArgumentList.Add($"--maxcpucount:{Math.Max(1, options.MaxCpuCount)}");
        start.ArgumentList.Add("-p:UseSharedCompilation=false");
        start.ArgumentList.Add("-p:ImportDirectoryBuildProps=false");
        start.ArgumentList.Add("-p:ImportDirectoryBuildTargets=false");
        start.ArgumentList.Add("-p:ImportDirectoryPackagesProps=false");
        start.ArgumentList.Add($"-p:RestoreConfigFile={nugetConfig}");
        start.ArgumentList.Add($"-p:RestorePackagesPath={Path.Combine(workingDirectory, "nuget-cache")}");

        var home = Path.Combine(workingDirectory, "home");
        var dotnetHome = Path.Combine(workingDirectory, "dotnet-home");
        WorkspaceFileSystem.CreateDirectory(home);
        WorkspaceFileSystem.CreateDirectory(dotnetHome);
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        start.Environment.Clear();
        foreach (var (name, value) in CreateChildEnvironment(
                     OperatingSystem.IsWindows(), path, home, dotnetHome, Environment.GetEnvironmentVariable))
        {
            start.Environment[name] = value;
        }

        using var process = new Process { StartInfo = start };
        var capture = new BoundedCapture(options.MaxOutputBytes);
        if (!process.Start())
        {
            throw new EditorValidationException($"Unable to start '{options.DotnetPath}'.");
        }

        var stdout = DrainAsync(process.StandardOutput, capture);
        var stderr = DrainAsync(process.StandardError, capture);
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
            await KillAndWaitAsync(process);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            await KillAndWaitAsync(process);
        }

        if (!process.HasExited)
        {
            await KillAndWaitAsync(process);
        }

        if (!process.HasExited)
        {
            throw new EditorValidationException("Compile process group did not terminate within the bounded wait.");
        }

        var drains = Task.WhenAll(stdout, stderr);
        if (await Task.WhenAny(drains, Task.Delay(KillWait)) != drains)
        {
            process.StandardOutput.Close();
            process.StandardError.Close();
            _ = await Task.WhenAny(drains, Task.Delay(TimeSpan.FromMilliseconds(250)));
        }

        return (process.ExitCode, capture.ToString(), timedOut, cancelled);
    }

    internal static IReadOnlyDictionary<string, string> CreateChildEnvironment(
        bool isWindows,
        string path,
        string home,
        string dotnetHome,
        Func<string, string?> readVariable)
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = path,
            ["HOME"] = home,
            ["DOTNET_CLI_HOME"] = dotnetHome,
            ["DOTNET_NOLOGO"] = "1",
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
        };
        if (isWindows)
        {
            foreach (var name in new[] { "SystemRoot", "WINDIR", "TEMP", "TMP", "USERPROFILE", "ComSpec" })
            {
                var value = readVariable(name);
                if (!string.IsNullOrEmpty(value)) environment[name] = value;
            }
        }
        return environment;
    }

    private static async Task DrainAsync(StreamReader reader, BoundedCapture capture)
    {
        var buffer = new char[4096];
        try
        {
            while (true)
            {
                var count = await reader.ReadAsync(buffer.AsMemory());
                if (count == 0) return;
                capture.Append(new string(buffer, 0, count));
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    private static async Task KillAndWaitAsync(Process process)
    {
        KillProcessGroup(process);
        if (await WaitForExitBoundedAsync(process, KillWait)) return;

        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        catch (NotSupportedException)
        {
            try { process.Kill(); } catch (InvalidOperationException) { }
        }

        _ = await WaitForExitBoundedAsync(process, KillWait);
    }

    private static void KillProcessGroup(Process process)
    {
        if (OperatingSystem.IsLinux())
        {
            if (!process.HasExited) _ = kill(-process.Id, 9);
            return;
        }

        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        catch (NotSupportedException)
        {
            try { process.Kill(); } catch (InvalidOperationException) { }
        }
    }

    private static async Task<bool> WaitForExitBoundedAsync(Process process, TimeSpan wait)
    {
        if (process.HasExited) return true;
        var exit = process.WaitForExitAsync();
        return await Task.WhenAny(exit, Task.Delay(wait)) == exit;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);

    private static void RemoveStaleBuildDirectories(string buildRoot)
    {
        var cutoff = DateTime.UtcNow - StaleBuildAge;
        foreach (var directory in Directory.EnumerateDirectories(buildRoot, "studio-compile-*", SearchOption.TopDirectoryOnly))
        {
            try
            {
                EnsureNoReparsePoints(directory, allowMissing: false);
                if (Directory.GetLastWriteTimeUtc(directory) < cutoff)
                {
                    EnsureNoReparsePoints(directory, allowMissing: false);
                    Directory.Delete(directory, recursive: true);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (EditorValidationException) { }
            catch (EditorPathException) { }
        }
    }

    private static void EnsureNoReparsePoints(string path, bool allowMissing)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath)!;
        var current = root;
        foreach (var segment in Path.GetRelativePath(root, fullPath)
                     .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                     .Where(segment => segment.Length > 0))
        {
            current = Path.Combine(current, segment);
            try
            {
                if (new FileInfo(current).LinkTarget is not null || new DirectoryInfo(current).LinkTarget is not null ||
                    (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new EditorValidationException("Reparse points are not allowed in compile paths.");
                }
            }
            catch (FileNotFoundException) when (allowMissing) { break; }
            catch (DirectoryNotFoundException) when (allowMissing) { break; }
        }
    }

    private static CompileDiagnosticDto MapDiagnostic(
        CompileDiagnosticDto diagnostic, string srcDirectory, string buildDirectory, IReadOnlyList<string> references)
    {
        var safeMessage = ScrubKnownPaths(diagnostic.Message, srcDirectory, buildDirectory, references);
        if (string.IsNullOrEmpty(diagnostic.File) || !Path.IsPathRooted(diagnostic.File))
        {
            return diagnostic with { Message = safeMessage };
        }

        var prefix = Path.TrimEndingDirectorySeparator(srcDirectory) + Path.DirectorySeparatorChar;
        var safeFile = diagnostic.File.StartsWith(prefix, StringComparison.Ordinal)
            ? Path.GetRelativePath(srcDirectory, diagnostic.File).Replace('\\', '/')
            : Path.GetFileName(diagnostic.File);
        return diagnostic with { File = safeFile, Message = safeMessage };
    }

    private static string ScrubKnownPaths(
        string message, string srcDirectory, string buildDirectory, IReadOnlyList<string> references)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var roots = new HashSet<string>(comparer) { srcDirectory, buildDirectory };
        foreach (var reference in references)
        {
            var directory = Path.GetDirectoryName(reference);
            if (!string.IsNullOrEmpty(directory)) roots.Add(directory);
        }

        var sanitized = message;
        foreach (var root in roots)
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            sanitized = sanitized.Replace(full + Path.DirectorySeparatorChar, string.Empty, comparison)
                .Replace(full + Path.AltDirectorySeparatorChar, string.Empty, comparison)
                .Replace(full, string.Empty, comparison);
            var slash = full.Replace('\\', '/');
            var backslash = full.Replace('/', '\\');
            sanitized = sanitized.Replace(slash + "/", string.Empty, comparison)
                .Replace(backslash + "\\", string.Empty, comparison)
                .Replace(slash, string.Empty, comparison)
                .Replace(backslash, string.Empty, comparison);
        }
        return ScrubAbsolutePaths(sanitized);
    }

    private static string ScrubAbsolutePaths(string message) => AbsolutePathPattern.Replace(message, match =>
    {
        var quote = match.Groups["quote"].Value;
        var path = match.Groups["quotedPath"].Success
            ? match.Groups["quotedPath"].Value
            : match.Groups["fileUriPath"].Success
                ? match.Groups["fileUriPath"].Value
                : match.Groups["unquotedPath"].Value;
        var trimmedPath = path.TrimEnd('.', ',', ';', ':', ')', ']');
        var suffix = path[trimmedPath.Length..];
        var fileName = Path.GetFileName(trimmedPath.Replace('\\', '/'));
        var replacement = string.IsNullOrEmpty(fileName) ? "[path]" : fileName;
        return quote + replacement + suffix + quote;
    });

    private CompileResultDto StaleResult(string currentHash, Stopwatch stopwatch, string message) =>
        new(currentHash, false, stopwatch.ElapsedMilliseconds,
            [ServiceDiagnostic("STUDIO001", message)]);

    private static CompileDiagnosticDto ServiceDiagnostic(string code, string message) =>
        new(string.Empty, 0, 0, 0, 0, "error", code, message);

    private static string TailWithoutAbsolutePathLines(string output)
    {
        var safeLines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !AbsolutePathPattern.IsMatch(line));
        return Tail(string.Join(Environment.NewLine, safeLines));
    }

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
            EnsureNoReparsePoints(path, allowMissing: true);
            if (Directory.Exists(path))
            {
                EnsureNoReparsePoints(path, allowMissing: false);
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (EditorValidationException) { }
        catch (EditorPathException) { }
    }

    private sealed class BoundedCapture(int limit)
    {
        private readonly StringBuilder _builder = new();
        private readonly object _sync = new();
        private int _bytes;

        public void Append(string? text)
        {
            if (string.IsNullOrEmpty(text) || limit <= 0) return;
            lock (_sync)
            {
                var remaining = limit - _bytes;
                if (remaining <= 0) return;
                var chars = 0;
                var bytes = 0;
                foreach (var rune in text.EnumerateRunes())
                {
                    if (rune.Utf8SequenceLength > remaining - bytes) break;
                    chars += rune.Utf16SequenceLength;
                    bytes += rune.Utf8SequenceLength;
                }
                _builder.Append(text.AsSpan(0, chars));
                _bytes += bytes;
            }
        }

        public override string ToString()
        {
            lock (_sync) return _builder.ToString();
        }
    }
}
