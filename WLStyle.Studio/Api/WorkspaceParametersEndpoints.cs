using System.Text.Json;
using WLStyle.Studio.Editor;

namespace QuantConnect.WLStyle.Studio.Api;

/// <summary>
/// GET /api/workspace/parameters?path= reads the literal AddParameter(...) calls of the strategy
/// class declared in that file (all partial parts plus base classes in the same compiled set:
/// the file plus shared/**) from Roslyn syntax trees only. No strategy code is run or loaded.
/// Broken syntax never produces a 500; what cannot be read is simply not listed. Same login and
/// CSRF protection as the other /api routes (the security middleware covers every /api route).
/// </summary>
public static class WorkspaceParametersEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapWorkspaceParametersEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/workspace/parameters", (HttpContext context, StrategyWorkspace workspace) =>
        {
            var path = context.Request.Query["path"].ToString();
            try
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    return Results.Json(new { error = "A workspace path is required." }, Json,
                        statusCode: StatusCodes.Status400BadRequest);
                }
                workspace.ValidateSourcePath(path);
                var snapshot = workspace.SnapshotScoped(path);
                var scan = WorkspaceParameters.Scan(snapshot, path);
                return Results.Json(new
                {
                    path,
                    sourceHash = SourceHash.Compute(snapshot[path]),
                    strategy = scan.StrategyTypeName,
                    parameters = scan.Parameters
                }, Json);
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
