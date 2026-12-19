using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Features;
using QuantConnect.WLStyle.Studio.Backtests;
using QuantConnect.WLStyle.Studio.Security;
using WLStyle.Studio.Editor;

namespace QuantConnect.WLStyle.Studio.Api;

public sealed class CreateStrategyRequest
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement> Unknown { get; set; } = new(StringComparer.Ordinal);
    public string Path { get; set; } = string.Empty;
}

public sealed class CloneStrategyRequest
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement> Unknown { get; set; } = new(StringComparer.Ordinal);
    public string Path { get; set; } = string.Empty;
    public string? SourcePath { get; set; }
    public string? BuiltIn { get; set; }
}

public sealed class RenameStrategyRequest
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement> Unknown { get; set; } = new(StringComparer.Ordinal);
    public string Path { get; set; } = string.Empty;
    public string NewPath { get; set; } = string.Empty;
    public string SourceHash { get; set; } = string.Empty;
}

public sealed class DeleteStrategyRequest
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement> Unknown { get; set; } = new(StringComparer.Ordinal);
    public string Path { get; set; } = string.Empty;
    public string SourceHash { get; set; } = string.Empty;
}

public sealed class RestoreTrashRequest
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement> Unknown { get; set; } = new(StringComparer.Ordinal);
    public string Id { get; set; } = string.Empty;
    public string? Path { get; set; }
}

public sealed class RestoreRunRequest
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement> Unknown { get; set; } = new(StringComparer.Ordinal);
    public string RunId { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
}

/// <summary>
/// Strategy file endpoints: list (workspace plus read-only built-ins), create from the template,
/// clone (workspace file or catalog built-in source), rename/move, delete to the recoverable
/// trash, trash list/restore, and restore a run's source as a new file. Every mutation holds the
/// workspace lock, never overwrites an existing target (atomic no-replace), requires the source
/// hash for rename and delete, and is refused while a compile is running. Built-in sources are
/// matched by parsed type name inside the configured Lean checkout — never by a client path.
/// Same body cap, login and CSRF protection as the other /api routes.
/// </summary>
public static class WorkspaceStrategiesEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapWorkspaceStrategiesEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/workspace/strategies", (StrategyWorkspace workspace, RunCoordinator coordinator,
            RootedPathResolver resolver, CompileService compile) =>
        {
            try
            {
                var workspaceStrategies = workspace.ListFiles().Select(file =>
                {
                    var normalized = file.Replace('\\', '/');
                    var slash = normalized.LastIndexOf('/');
                    return new
                    {
                        path = normalized,
                        folder = slash < 0 ? null : normalized[..slash],
                        name = Path.GetFileNameWithoutExtension(normalized),
                        shared = normalized.StartsWith("shared/", StringComparison.Ordinal)
                    };
                }).ToArray();
                // cloneable/reason come from the same code the clone endpoint uses, parsed with
                // the Release configuration symbols a workspace run build uses.
                var builtInSources = WorkspaceBuiltInSources.FindAll(coordinator, resolver,
                    compile.RunAssemblyReferences, WorkspaceBuildIdentity.Configuration);
                var builtIns = coordinator.Catalog.List().Select(descriptor =>
                {
                    var match = builtInSources.TryGetValue(descriptor.TypeName, out var found)
                        ? found
                        : new WorkspaceBuiltInSources.Match(null, null, null, false,
                            $"'{descriptor.TypeName}' is not a built-in strategy in the catalog.", NotFound: true);
                    return new
                    {
                        typeName = descriptor.TypeName,
                        displayName = descriptor.DisplayName,
                        readOnly = true,
                        cloneable = match.Cloneable,
                        reason = match.Reason
                    };
                }).ToArray();
                return Results.Json(new { workspace = workspaceStrategies, builtIns }, Json);
            }
            catch (Exception exception)
            {
                return Error(exception);
            }
        });

        endpoints.MapPost("/api/workspace/strategies/create", async (HttpContext context,
            WorkspaceStrategyFiles files) =>
        {
            try
            {
                var request = await ReadBody<CreateStrategyRequest>(context);
                if (request == null || request.Unknown.Count != 0 || string.IsNullOrWhiteSpace(request.Path))
                {
                    return BadRequest("A JSON body with path is required; unknown fields are refused.");
                }
                var className = StrategySourceEditor.ClassNameForPath(request.Path);
                if (!StrategySourceEditor.IsValidClassName(className))
                {
                    return BadRequest("The file name must be a valid C# identifier and not a keyword.");
                }
                var created = files.CreateNew(request.Path, StrategyTemplate.Create(className));
                return Results.Json(new { path = created.Path, sourceHash = created.SourceHash }, Json,
                    statusCode: StatusCodes.Status201Created);
            }
            catch (Exception exception)
            {
                return Error(exception);
            }
        });

        endpoints.MapPost("/api/workspace/strategies/clone", async (HttpContext context,
            WorkspaceStrategyFiles files, RunCoordinator coordinator,
            RootedPathResolver resolver, CompileService compile) =>
        {
            try
            {
                var request = await ReadBody<CloneStrategyRequest>(context);
                if (request == null || request.Unknown.Count != 0 || string.IsNullOrWhiteSpace(request.Path)
                    || (request.SourcePath == null) == (request.BuiltIn == null))
                {
                    return BadRequest(
                        "A JSON body with path and exactly one of sourcePath or builtIn is required; unknown fields are refused.");
                }
                var className = StrategySourceEditor.ClassNameForPath(request.Path);
                if (!StrategySourceEditor.IsValidClassName(className))
                {
                    return BadRequest("The target file name must be a valid C# identifier and not a keyword.");
                }
                if (request.SourcePath != null)
                {
                    var created = files.CloneFromWorkspace(request.SourcePath, request.Path);
                    return Results.Json(new { path = created.Path, sourceHash = created.SourceHash }, Json,
                        statusCode: StatusCodes.Status201Created);
                }
                var builtIn = CloneBuiltIn(request.BuiltIn!, request.Path, className, files, coordinator,
                    resolver, compile.RunAssemblyReferences, WorkspaceBuildIdentity.Configuration);
                return Results.Json(new { path = builtIn.Path, sourceHash = builtIn.SourceHash }, Json,
                    statusCode: StatusCodes.Status201Created);
            }
            catch (Exception exception)
            {
                return Error(exception);
            }
        });

        endpoints.MapPost("/api/workspace/strategies/rename", async (HttpContext context,
            WorkspaceStrategyFiles files, StrategyWorkspace workspace) =>
        {
            try
            {
                var request = await ReadBody<RenameStrategyRequest>(context);
                if (request == null || request.Unknown.Count != 0
                    || string.IsNullOrWhiteSpace(request.Path) || string.IsNullOrWhiteSpace(request.NewPath)
                    || string.IsNullOrWhiteSpace(request.SourceHash))
                {
                    return BadRequest("A JSON body with path, newPath and sourceHash is required; unknown fields are refused.");
                }
                files.Rename(request.Path, request.NewPath, request.SourceHash);
                var moved = workspace.Read(request.NewPath);
                return Results.Json(new { path = moved.Path, sourceHash = moved.SourceHash }, Json);
            }
            catch (Exception exception)
            {
                return Error(exception);
            }
        });

        endpoints.MapPost("/api/workspace/strategies/delete", async (HttpContext context,
            WorkspaceStrategyFiles files) =>
        {
            try
            {
                var request = await ReadBody<DeleteStrategyRequest>(context);
                if (request == null || request.Unknown.Count != 0
                    || string.IsNullOrWhiteSpace(request.Path) || string.IsNullOrWhiteSpace(request.SourceHash))
                {
                    return BadRequest("A JSON body with path and sourceHash is required; unknown fields are refused.");
                }
                var trashId = files.Delete(request.Path, request.SourceHash);
                return Results.Json(new { trashId }, Json);
            }
            catch (Exception exception)
            {
                return Error(exception);
            }
        });

        endpoints.MapGet("/api/workspace/trash", (WorkspaceStrategyFiles files) =>
        {
            try
            {
                return Results.Json(new { entries = files.ListTrash() }, Json);
            }
            catch (Exception exception)
            {
                return Error(exception);
            }
        });

        endpoints.MapPost("/api/workspace/trash/restore", async (HttpContext context,
            WorkspaceStrategyFiles files, StrategyWorkspace workspace) =>
        {
            try
            {
                var request = await ReadBody<RestoreTrashRequest>(context);
                if (request == null || request.Unknown.Count != 0 || string.IsNullOrWhiteSpace(request.Id))
                {
                    return BadRequest("A JSON body with id (and an optional path) is required; unknown fields are refused.");
                }
                var target = files.RestoreTrash(request.Id, request.Path);
                var restored = workspace.Read(target);
                return Results.Json(new { path = restored.Path, sourceHash = restored.SourceHash }, Json);
            }
            catch (Exception exception)
            {
                return Error(exception);
            }
        });

        endpoints.MapPost("/api/workspace/strategies/restore-run", async (HttpContext context,
            WorkspaceStrategyFiles files, StrategyWorkspace workspace, RunCoordinator coordinator) =>
        {
            try
            {
                var request = await ReadBody<RestoreRunRequest>(context);
                if (request == null || request.Unknown.Count != 0
                    || string.IsNullOrWhiteSpace(request.RunId) || string.IsNullOrWhiteSpace(request.Path))
                {
                    return BadRequest("A JSON body with runId and path is required; unknown fields are refused.");
                }
                if (coordinator.Get(request.RunId) == null)
                {
                    return Results.Json(new { error = "unknown-run" }, Json,
                        statusCode: StatusCodes.Status404NotFound);
                }
                WorkspaceRunSource source;
                try
                {
                    source = coordinator.ReadSource(request.RunId);
                }
                catch (RunSourceMismatchException)
                {
                    return Results.Json(new { error = "source-changed" }, Json,
                        statusCode: StatusCodes.Status409Conflict);
                }
                if (source == null)
                {
                    return Results.Json(new { error = "source-unavailable" }, Json,
                        statusCode: StatusCodes.Status404NotFound);
                }
                var selected = source.Files.FirstOrDefault(file =>
                    string.Equals(file.Path, source.WorkspacePath, StringComparison.Ordinal));
                if (selected == null)
                {
                    return Results.Json(new { error = "source-unavailable" }, Json,
                        statusCode: StatusCodes.Status404NotFound);
                }
                var created = files.CreateNew(request.Path, selected.Text);
                // shared/** is never changed; report the shared files that now differ from the run.
                var differing = new List<string>();
                foreach (var file in source.Files.Where(file =>
                             file.Path.StartsWith("shared/", StringComparison.Ordinal)))
                {
                    string? current = null;
                    try
                    {
                        current = workspace.Read(file.Path).SourceHash;
                    }
                    catch (EditorNotFoundException)
                    {
                        // Missing now: differs from the run.
                    }
                    if (current == null
                        || !string.Equals(current, file.SourceHash, StringComparison.OrdinalIgnoreCase))
                    {
                        differing.Add(file.Path);
                    }
                }
                return Results.Json(new
                {
                    path = created.Path,
                    sourceHash = created.SourceHash,
                    differingShared = differing
                }, Json, statusCode: StatusCodes.Status201Created);
            }
            catch (Exception exception)
            {
                return Error(exception);
            }
        });

        return endpoints;
    }

    /// <summary>
    /// Clones a catalog built-in from its source in Algorithm.CSharp/WLStyle of the configured
    /// Lean checkout, matched by parsed type name (never by a client-supplied path), renamed to
    /// the target file's class name by the semantic routine — exactly the tokens whose symbol is
    /// the strategy class, verified by recompiling the renamed text in memory. Cloneability is
    /// decided by the same code that feeds the strategies list: no source file, several declaring
    /// files, a file declaring several runnable strategies, or a rename that would introduce
    /// errors or change bindings are refused; a particular target name can still be refused.
    /// </summary>
    private static SourceFileDto CloneBuiltIn(string typeName, string targetPath, string className,
        WorkspaceStrategyFiles files, RunCoordinator coordinator, RootedPathResolver resolver,
        IReadOnlyList<string> referencePaths, string configuration)
    {
        var sources = WorkspaceBuiltInSources.FindAll(coordinator, resolver, referencePaths, configuration);
        if (!sources.TryGetValue(typeName, out var match))
        {
            throw new EditorNotFoundException($"'{typeName}' is not a built-in strategy in the catalog.");
        }
        if (match.NotFound)
        {
            throw new EditorNotFoundException(match.Reason
                ?? $"No built-in source file declares '{typeName}'.");
        }
        if (!match.Cloneable)
        {
            throw new EditorValidationException(match.Reason
                ?? $"'{typeName}' cannot be cloned.");
        }
        var references = StrategySemantics.AnalysisReferences(referencePaths);
        var builtInSources = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [match.FileName!] = System.Text.Encoding.UTF8.GetBytes(match.Text!)
        };
        var renamed = StrategySourceEditor.RenameStrategyClass(builtInSources, match.FileName!,
                className, references, out var reason, configuration)
            ?? throw new EditorValidationException(
                $"The class '{match.OldName}' could not be renamed to '{className}': {reason}.");
        // Built-ins carry no workspace settings; only the source is copied.
        return files.CreateNew(targetPath, renamed);
    }

    private static async Task<T?> ReadBody<T>(HttpContext context) where T : class
    {
        if (context.Request.ContentLength is { } bodyLength && bodyLength > BacktestsEndpoints.MaxBodyBytes)
        {
            throw new EditorRequestTooLargeException("Request body is too large.");
        }
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { } bodySize && !bodySize.IsReadOnly)
        {
            bodySize.MaxRequestBodySize = BacktestsEndpoints.MaxBodyBytes;
        }
        return await JsonSerializer.DeserializeAsync<T>(context.Request.Body, Json, context.RequestAborted);
    }

    private static IResult BadRequest(string message) =>
        Results.Json(new { error = message }, Json, statusCode: StatusCodes.Status400BadRequest);

    private static IResult Error(Exception exception) => exception switch
    {
        EditorConflictException conflict => Results.Json(
            new { error = conflict.Message, currentSourceHash = conflict.CurrentSourceHash }, Json,
            statusCode: StatusCodes.Status409Conflict),
        EditorRenamePendingException => Results.Json(new { error = "rename-pending" }, Json,
            statusCode: StatusCodes.Status409Conflict),
        EditorCompileBusyException => Results.Json(new { error = "compile-busy" }, Json,
            statusCode: StatusCodes.Status409Conflict),
        EditorNotFoundException notFound => Results.Json(new { error = notFound.Message }, Json,
            statusCode: StatusCodes.Status404NotFound),
        EditorRequestTooLargeException => Results.Json(new { error = "request-too-large" }, Json,
            statusCode: StatusCodes.Status413PayloadTooLarge),
        EditorPathException or EditorValidationException or JsonException => Results.Json(
            new { error = exception.Message }, Json, statusCode: StatusCodes.Status400BadRequest),
        OperationCanceledException => Results.Empty,
        _ => Results.Json(new { error = "request-failed" }, Json,
            statusCode: StatusCodes.Status500InternalServerError)
    };
}
