using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using QuantConnect.WLStyle.Studio.Backtests;
using WLStyle.Studio.Editor;

namespace QuantConnect.WLStyle.Studio.Api;

/// <summary>
/// Workspace run endpoints: POST /api/workspace/runs compiles one workspace file plus shared/**
/// and backtests exactly that build; GET /api/workspace/runs?strategyId= lists the runs of one
/// strategy id (so a rename keeps them findable) with the recorded source hashes and settings the
/// workspace page needs for its "Outdated" badge; GET /api/workspace/runs?path= lists them by the
/// recorded workspace path instead, for a strategy whose settings file is corrupt (no readable
/// id); GET /api/workspace/source-state?path= returns the current scoped hashes (selected file
/// plus shared/**) to compare against; GET /api/runs/{id}/source returns the sources a workspace
/// run recorded. Same body cap, login and CSRF protection as the existing endpoints (the security
/// middleware covers every /api route).
/// </summary>
public static class WorkspaceRunsEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapWorkspaceRunsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/workspace/runs", (HttpContext context, RunCoordinator coordinator,
            StrategyWorkspace workspace) =>
        {
            var strategyId = context.Request.Query["strategyId"].ToString();
            var path = context.Request.Query["path"].ToString();
            if (!string.IsNullOrEmpty(path))
            {
                // Fallback for a strategy whose settings file is corrupt (its id is unreadable):
                // the runs are found by the workspace path each run recorded at run time. A rename
                // keeps the id findable, so the page uses this only when no id is available.
                try
                {
                    workspace.RefuseIfRenamePendingPath(path);
                    workspace.ValidateSourcePath(path);
                }
                catch (EditorRenamePendingException)
                {
                    return Results.Json(new { error = "rename-pending" }, Json,
                        statusCode: StatusCodes.Status409Conflict);
                }
                catch (EditorNotFoundException exception)
                {
                    return Results.Json(new { error = exception.Message }, Json,
                        statusCode: StatusCodes.Status404NotFound);
                }
                catch (Exception exception) when (exception is EditorPathException or EditorValidationException)
                {
                    return Results.Json(new { error = exception.Message }, Json,
                        statusCode: StatusCodes.Status400BadRequest);
                }
                var byPath = coordinator.List()
                    .Where(manifest => WorkspaceSourceFacts.IsValid(manifest.WorkspaceSource)
                        && string.Equals(manifest.WorkspaceSource.WorkspacePath, path, StringComparison.Ordinal))
                    .OrderByDescending(manifest => manifest.CreatedUtc)
                    .Select(ProjectWorkspaceRun)
                    .ToArray();
                return Results.Json(new { path, runs = byPath }, Json);
            }
            if (!StudioSettingsStore.IdPattern.IsMatch(strategyId ?? string.Empty))
            {
                return Results.Json(new { error = "A valid strategyId is required." }, Json,
                    statusCode: StatusCodes.Status400BadRequest);
            }
            var runs = coordinator.List()
                .Where(manifest => string.Equals(manifest.StrategyId, strategyId, StringComparison.Ordinal))
                .OrderByDescending(manifest => manifest.CreatedUtc)
                .Select(ProjectWorkspaceRun)
                .ToArray();
            return Results.Json(new { strategyId, runs }, Json);
        });

        endpoints.MapGet("/api/workspace/source-state", (HttpContext context, StrategyWorkspace workspace) =>
        {
            var path = context.Request.Query["path"].ToString();
            try
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    return Results.Json(new { error = "A workspace path is required." }, Json,
                        statusCode: StatusCodes.Status400BadRequest);
                }
                workspace.RefuseIfRenamePendingPath(path);
                // The scoped compile set exactly as a run build sees it: the selected file plus
                // shared/**, with the same per-file and aggregate hashes the run manifest records.
                var snapshot = workspace.SnapshotScoped(path);
                var files = snapshot.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => new { path = pair.Key, sourceHash = SourceHash.Compute(pair.Value) })
                    .ToArray();
                return Results.Json(new
                {
                    path,
                    aggregateHash = workspace.AggregateHash(snapshot),
                    files
                }, Json);
            }
            catch (EditorRenamePendingException)
            {
                return Results.Json(new { error = "rename-pending" }, Json,
                    statusCode: StatusCodes.Status409Conflict);
            }
            catch (EditorNotFoundException exception)
            {
                return Results.Json(new { error = exception.Message }, Json,
                    statusCode: StatusCodes.Status404NotFound);
            }
            catch (Exception exception) when (exception is EditorPathException or EditorValidationException)
            {
                return Results.Json(new { error = exception.Message }, Json,
                    statusCode: StatusCodes.Status400BadRequest);
            }
        });

        endpoints.MapPost("/api/workspace/runs", async (HttpContext context, WorkspaceRunService service) =>
        {
            if (context.Request.ContentLength is { } bodyLength && bodyLength > BacktestsEndpoints.MaxBodyBytes)
            {
                return Results.BadRequest(new { errors = new[] { new ValidationError("request", "Request body is too large.") } });
            }
            // Cap chunked requests (no Content-Length) at the server level, the way login does.
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { } bodySize
                && !bodySize.IsReadOnly)
            {
                bodySize.MaxRequestBodySize = BacktestsEndpoints.MaxBodyBytes;
            }
            WorkspaceRunRequest request;
            try
            {
                request = await JsonSerializer.DeserializeAsync<WorkspaceRunRequest>(
                    context.Request.Body, Json, context.RequestAborted);
            }
            catch (BadHttpRequestException exception)
                when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                return Results.BadRequest(new { errors = new[] { new ValidationError("request", "Request body is too large.") } });
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                // The client disconnected while the body was read; nothing was started.
                return Results.Empty;
            }
            catch (Exception exception) when (exception is JsonException or NotSupportedException
                                               or InvalidOperationException or ArgumentException)
            {
                return Results.BadRequest(new { errors = new[] { new ValidationError("request", "Malformed JSON.") } });
            }
            try
            {
                var run = await service.StartAsync(request, context.RequestAborted);
                return Results.Json(new { id = run.Id, status = run.Status, resultUrl = run.ResultUrl },
                    Json, statusCode: StatusCodes.Status202Accepted);
            }
            catch (WorkspaceSourceChangedException)
            {
                return Results.Json(new { error = "source-changed" }, Json, statusCode: StatusCodes.Status409Conflict);
            }
            catch (WorkspaceCompileFailedException failed)
            {
                return Results.Json(new
                {
                    error = "compile-failed",
                    sourceHash = failed.Result.SourceHash,
                    durationMs = failed.Result.DurationMs,
                    diagnostics = failed.Result.Diagnostics
                }, Json, statusCode: StatusCodes.Status422UnprocessableEntity);
            }
            catch (SettingsRejectedException rejected)
            {
                return Results.BadRequest(new { errors = rejected.Errors });
            }
            catch (EditorCompileBusyException)
            {
                return Results.Json(new { error = "compile-busy" }, Json, statusCode: StatusCodes.Status429TooManyRequests);
            }
            catch (EditorNotFoundException exception)
            {
                return Results.Json(new { error = exception.Message }, Json, statusCode: StatusCodes.Status404NotFound);
            }
            catch (EditorRenamePendingException)
            {
                return Results.Json(new { error = "rename-pending" }, Json, statusCode: StatusCodes.Status409Conflict);
            }
            catch (Exception exception) when (exception is EditorPathException or EditorValidationException)
            {
                return Results.Json(new { error = exception.Message }, Json, statusCode: StatusCodes.Status400BadRequest);
            }
            catch (RunActiveException)
            {
                return Results.Json(new { error = "another-run-active" }, Json, statusCode: StatusCodes.Status409Conflict);
            }
            catch (RunnerQuarantinedException quarantined)
            {
                return Results.Json(new { error = "runner-quarantined", code = quarantined.Code }, Json,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            catch (BuildUnverifiableException)
            {
                return Results.Json(new { error = "build-unverifiable" }, Json, statusCode: StatusCodes.Status409Conflict);
            }
            catch (BuildChangedException changed)
            {
                return Results.Json(new { error = FailureCodes.BuildChanged, id = changed.Id }, Json,
                    statusCode: StatusCodes.Status409Conflict);
            }
            catch (RunnerUnavailableException)
            {
                return Results.Json(new { error = "runner-unavailable" }, Json,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                // The client disconnected during the compile; the compile was cancelled and no run started.
                return Results.Empty;
            }
            catch (Exception)
            {
                return Results.Json(new { error = "run-not-created" }, Json,
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        });

        endpoints.MapGet("/api/runs/{id}/source", (string id, RunCoordinator coordinator) =>
        {
            try
            {
                if (coordinator.Get(id) == null)
                {
                    return Results.Json(new { error = "unknown-run" }, Json, statusCode: StatusCodes.Status404NotFound);
                }
                var source = coordinator.ReadSource(id);
                return source == null
                    ? Results.Json(new { error = "source-unavailable" }, Json, statusCode: StatusCodes.Status404NotFound)
                    : Results.Json(source, Json);
            }
            catch (RunSourceMismatchException)
            {
                return Results.Json(new { error = "source-changed" }, Json, statusCode: StatusCodes.Status409Conflict);
            }
            catch (Exception exception)
            {
                return BacktestsEndpoints.Failure(exception);
            }
        });

        return endpoints;
    }

    /// <summary>
    /// Projects one workspace run manifest for the workspace page's run list: identity, status,
    /// times, the result link, the recorded source (selected path, per-file hashes, aggregate
    /// hash) and the run's settings in the same shape the settings API serves, so the page can
    /// compare them field by field for its "Outdated" badge. Fields that fail their shape checks
    /// are served as absent, never guessed; a manifest that predates the workspace record projects
    /// with nulls.
    /// </summary>
    private static object ProjectWorkspaceRun(RunManifest manifest)
    {
        var legacy = manifest.SchemaVersion < RunStore.CurrentSchema;
        var source = !legacy && WorkspaceSourceFacts.IsValid(manifest.WorkspaceSource)
            ? manifest.WorkspaceSource
            : null;
        var status = RunStatus.All.Contains(manifest.Status, StringComparer.Ordinal)
            ? manifest.Status
            : RunView.Unavailable;
        var id = RunView.IsValidId(manifest.Id ?? string.Empty) ? manifest.Id : RunView.Unavailable;
        var resultId = status == RunStatus.Completed
            && string.Equals(manifest.ResultId, manifest.Id, StringComparison.Ordinal)
            && RunView.IsValidId(manifest.Id ?? string.Empty)
                ? manifest.Id
                : string.Empty;
        StrategySettingsData settings = null;
        if (!legacy)
        {
            decimal? sizerAmount = null;
            if (decimal.TryParse(manifest.Requested?.SizerAmount, NumberStyles.Number,
                    CultureInfo.InvariantCulture, out var parsed))
            {
                sizerAmount = parsed;
            }
            settings = new StrategySettingsData
            {
                Symbols = manifest.Symbols ?? Array.Empty<string>(),
                Resolution = manifest.Resolution ?? string.Empty,
                StartDate = manifest.StartDate ?? string.Empty,
                EndDate = manifest.EndDate ?? string.Empty,
                StartingCapital = manifest.StartingCapital,
                MarginFactor = manifest.MarginFactor,
                Sizer = manifest.Sizer ?? string.Empty,
                SizerAmount = sizerAmount,
                CommissionPerShare = manifest.CommissionPerShare,
                SlippagePercent = manifest.SlippagePercent,
                Parameters = manifest.Parameters != null
                    ? new Dictionary<string, string>(manifest.Parameters, StringComparer.Ordinal)
                    : new Dictionary<string, string>(StringComparer.Ordinal)
            };
        }
        var capture = ProjectChartCapture(manifest);
        return new
        {
            id,
            status,
            createdUtc = manifest.CreatedUtc,
            startedUtc = manifest.StartedUtc,
            completedUtc = manifest.CompletedUtc,
            resultId,
            workspacePath = source?.WorkspacePath,
            aggregateHash = source?.AggregateHash,
            fileHashes = source?.FileHashes,
            settings,
            chartCapture = capture
        };
    }

    /// <summary>
    /// The chart capture of one workspace run as the page needs it: the captured symbols, the
    /// requested symbols that were left out with the reason (not accepted by the engine's ticker
    /// grammar, beyond the capture limit of 8, or capture disabled), and the reason nothing was
    /// captured when that is the case. Null for a manifest that predates the workspace record.
    /// Internal so the reason mirror is unit-tested directly against constructed manifests.
    /// </summary>
    internal static object? ProjectChartCapture(RunManifest manifest)
    {
        if (manifest.SchemaVersion < RunStore.CurrentSchema)
        {
            return null;
        }
        var requested = (manifest.Symbols ?? Array.Empty<string>())
            .Where(symbol => symbol is { Length: > 0 and <= 64 })
            .ToArray();
        var capture = manifest.Requested?.ChartCapture;
        var captured = capture is { Enabled: true }
            ? (capture.Symbols ?? Array.Empty<string>())
                .Where(symbol => symbol is { Length: <= 32 })
                .Take(ChartCaptureBudget.MaxSymbols)
                .ToArray()
            : Array.Empty<string>();
        var capturedSet = new HashSet<string>(captured, StringComparer.OrdinalIgnoreCase);
        // The reason mirrors the capture defaulting exactly: symbols are normalized (trimmed,
        // upper-cased) before the grammar check, as the run treats them, so a lower-case ticker
        // the run trades is capturable; one the grammar still refuses was never capturable, and
        // a valid one beyond the first 8 hit the limit.
        var leftOut = requested
            .Where(symbol => !capturedSet.Contains(BacktestValidation.NormalizeEngineSymbol(symbol)))
            .Select(symbol => new
            {
                symbol,
                reason = !BacktestValidation.IsEngineSymbol(BacktestValidation.NormalizeEngineSymbol(symbol))
                    ? "not accepted by the engine's ticker grammar"
                    : capture is { Enabled: true }
                        ? $"beyond the capture limit of {ChartCaptureBudget.MaxSymbols} symbols"
                        : "chart capture was disabled for this run"
            })
            .ToArray();
        string? offReason = null;
        if (captured.Length == 0)
        {
            var accepted = requested.Count(symbol =>
                BacktestValidation.IsEngineSymbol(BacktestValidation.NormalizeEngineSymbol(symbol)));
            offReason = requested.Length == 0
                ? "no symbols were chosen for this run"
                : accepted == 0
                    ? "no symbol the engine's ticker grammar accepts was chosen"
                    : capture is { Enabled: false }
                        ? "chart capture was disabled for this run"
                        : "chart capture was not requested for this run";
        }
        return new
        {
            enabled = captured.Length > 0,
            symbols = captured,
            leftOut,
            offReason
        };
    }
}
