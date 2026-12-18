using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using QuantConnect.WLStyle.Studio.Backtests;
using WLStyle.Studio.Editor;

namespace QuantConnect.WLStyle.Studio.Api;

/// <summary>
/// Workspace run endpoints: POST /api/workspace/runs compiles one workspace file plus shared/**
/// and backtests exactly that build; GET /api/runs/{id}/source returns the sources a workspace
/// run recorded. Same body cap, login and CSRF protection as the existing endpoints (the security
/// middleware covers every /api route).
/// </summary>
public static class WorkspaceRunsEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapWorkspaceRunsEndpoints(this IEndpointRouteBuilder endpoints)
    {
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
}
