using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Features;
using QuantConnect.WLStyle.Studio.Backtests;
using WLStyle.Studio.Editor;

namespace QuantConnect.WLStyle.Studio.Api;

/// <summary>Body of PUT /api/workspace/settings?path=.</summary>
public sealed class PutSettingsRequest
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement> Unknown { get; set; } = new(StringComparer.Ordinal);

    public string BaseRevision { get; set; } = string.Empty;
    public StrategySettingsData Settings { get; set; } = new();
}

/// <summary>
/// GET/PUT /api/workspace/settings?path= — the per-strategy remembered settings stored at
/// .studio/strategies/&lt;path&gt;.json. PUT carries the revision it was based on (409 on
/// mismatch, as for source files); writes are atomic and flushed; unknown fields are refused.
/// Only structure is checked here (correct JSON types, bounded lengths) — full validation stays
/// at run time. A missing file gives empty settings; a corrupt file is a clear 422 and is never
/// overwritten silently. Same body cap, login and CSRF protection as the other /api routes.
/// </summary>
public static class WorkspaceSettingsEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapWorkspaceSettingsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/workspace/settings", (HttpContext context, StrategyWorkspace workspace,
            StudioSettingsStore store) =>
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
                workspace.ValidateSourcePath(path);
                var snapshot = store.Read(path);
                if (snapshot.Corrupt)
                {
                    return Results.Json(new { error = "settings-corrupt", revision = snapshot.Revision }, Json,
                        statusCode: StatusCodes.Status422UnprocessableEntity);
                }
                return Results.Json(new
                {
                    path,
                    id = snapshot.Id,
                    revision = snapshot.Revision,
                    settings = snapshot.Settings
                }, Json);
            }
            catch (EditorNotFoundException exception)
            {
                return Results.Json(new { error = exception.Message }, Json,
                    statusCode: StatusCodes.Status404NotFound);
            }
            catch (EditorRenamePendingException)
            {
                return Results.Json(new { error = "rename-pending" }, Json,
                    statusCode: StatusCodes.Status409Conflict);
            }
            catch (Exception exception) when (exception is EditorPathException or EditorValidationException)
            {
                return Results.Json(new { error = exception.Message }, Json,
                    statusCode: StatusCodes.Status400BadRequest);
            }
        });

        endpoints.MapPut("/api/workspace/settings", async (HttpContext context, StrategyWorkspace workspace,
            StudioSettingsStore store) =>
        {
            if (context.Request.ContentLength is { } bodyLength && bodyLength > BacktestsEndpoints.MaxBodyBytes)
            {
                return Results.BadRequest(new { errors = new[] { new ValidationError("request", "Request body is too large.") } });
            }
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { } bodySize
                && !bodySize.IsReadOnly)
            {
                bodySize.MaxRequestBodySize = BacktestsEndpoints.MaxBodyBytes;
            }
            var path = context.Request.Query["path"].ToString();
            PutSettingsRequest request;
            try
            {
                request = await JsonSerializer.DeserializeAsync<PutSettingsRequest>(
                    context.Request.Body, Json, context.RequestAborted);
            }
            catch (BadHttpRequestException exception)
                when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                return Results.BadRequest(new { errors = new[] { new ValidationError("request", "Request body is too large.") } });
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                return Results.Empty;
            }
            catch (Exception exception) when (exception is JsonException or NotSupportedException
                                               or InvalidOperationException or ArgumentException)
            {
                return Results.BadRequest(new { errors = new[] { new ValidationError("request", "Malformed JSON.") } });
            }
            try
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    return Results.Json(new { error = "A workspace path is required." }, Json,
                        statusCode: StatusCodes.Status400BadRequest);
                }
                if (request == null || request.Unknown.Count != 0 || request.Settings == null)
                {
                    return Results.BadRequest(new
                    {
                        errors = new[] { new ValidationError("request", "A JSON body with baseRevision and settings is required; unknown fields are refused.") }
                    });
                }
                workspace.RefuseIfRenamePendingPath(path);
                workspace.ValidateSourcePath(path);
                var snapshot = store.Write(path, request.BaseRevision ?? string.Empty, request.Settings);
                return Results.Json(new
                {
                    path,
                    id = snapshot.Id,
                    revision = snapshot.Revision,
                    settings = snapshot.Settings
                }, Json);
            }
            catch (SettingsConflictException conflict)
            {
                return Results.Json(new { error = conflict.Message, revision = conflict.CurrentRevision }, Json,
                    statusCode: StatusCodes.Status409Conflict);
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
        return endpoints;
    }
}
