using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using WLStyle.Studio.Editor;

namespace WLStyle.Studio.Api;

/// <summary>
/// HTTP surface of P5-D1. The wire shapes are fixed so the editor UI can be
/// built against them independently of the host bootstrap (P5-A1).
/// </summary>
public static class EditorEndpoints
{
    public static IEndpointRouteBuilder MapEditorEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/editor");

        group.MapGet("/files", (StrategyWorkspace workspace) =>
        {
            try
            {
                return Results.Ok(new EditorFileListDto(workspace.ListFiles()));
            }
            catch (Exception ex) when (TryClientError(ex, out var status))
            {
                return Results.Json(new { error = ex.Message }, statusCode: status);
            }
        });

        group.MapGet("/files/{*path}", (HttpContext context, StrategyWorkspace workspace, string path) =>
        {
            try
            {
                return Results.Ok(workspace.Read(NormalizePath(path)));
            }
            catch (Exception ex) when (TryClientError(ex, out var status))
            {
                return Results.Json(new { error = ex.Message }, statusCode: status);
            }
        });

        group.MapPut("/files/{*path}", async (HttpContext context, StrategyWorkspace workspace, string path,
            CancellationToken cancellationToken) =>
        {
            try
            {
                var request = await EditorRequestBodyReader.ReadSaveRequestAsync(context.Request, cancellationToken);
                if (request is null || request.Text is null)
                {
                    return Results.BadRequest(new { error = "A JSON body with a non-null text value and baseSourceHash is required." });
                }

                return Results.Ok(workspace.Write(NormalizePath(path), request));
            }
            catch (EditorConflictException ex)
            {
                return Results.Json(new { error = ex.Message, currentSourceHash = ex.CurrentSourceHash },
                    statusCode: StatusCodes.Status409Conflict);
            }
            catch (Exception ex) when (TryClientError(ex, out var status))
            {
                return Results.Json(new { error = ex.Message }, statusCode: status);
            }
        });

        group.MapPost("/compile", async (HttpContext context, CompileService compile,
            CancellationToken cancellationToken) =>
        {
            try
            {
                var request = await EditorRequestBodyReader.ReadCompileRequestAsync(context.Request, cancellationToken)
                              ?? new CompileRequestDto();
                var result = await compile.CompileAsync(request, cancellationToken);
                return Results.Ok(result);
            }
            catch (Exception ex) when (TryClientError(ex, out var status))
            {
                return Results.Json(new { error = ex.Message }, statusCode: status);
            }
        });

        return endpoints;
    }

    private static string NormalizePath(string path) => path.TrimStart('/');

    private static bool TryClientError(Exception exception, out int status)
    {
        if (exception is JsonException)
        {
            status = StatusCodes.Status400BadRequest;
            return true;
        }

        status = exception switch
        {
            EditorRequestTooLargeException => StatusCodes.Status413PayloadTooLarge,
            EditorCompileBusyException => StatusCodes.Status429TooManyRequests,
            EditorRenamePendingException => StatusCodes.Status409Conflict,
            EditorNotFoundException => StatusCodes.Status404NotFound,
            EditorPathException or EditorValidationException => StatusCodes.Status400BadRequest,
            _ => 0
        };
        return status != 0;
    }
}
