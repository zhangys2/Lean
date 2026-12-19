using System.Text.Json;
using QuantConnect.WLStyle.Studio.Backtests;
using WLStyle.Studio.Editor;

namespace QuantConnect.WLStyle.Studio.Api;

/// <summary>
/// GET /api/workspace/parameters?path= reads the AddParameter(...) calls of the strategy class
/// declared in that file (all partial parts plus base classes in the same compiled set: the file
/// plus shared/**) from one in-memory Roslyn compilation — the semantic model binds the calls
/// against the same references a run compiles with; no strategy code is run or loaded and the
/// compilation is never emitted. The scan parses with the Release configuration symbols a
/// workspace run build uses (WorkspaceBuildIdentity.Configuration), not the editor's own
/// configuration, so a parameter inside #if RELEASE / #if DEBUG is listed exactly as the run
/// gate will see it. Broken syntax never produces a 500; what cannot be read is simply
/// not listed, and an unresolvable base chain, several strategies or a missing reference set
/// return a clear `reason` with no editable rows. The response also carries the strategy's
/// setting capabilities, read from its WLStudioCapabilities attribute in the same semantic model
/// and turned into capabilities by the same mapping StrategyCatalog uses; when they cannot be
/// read (no strategy, no engine contract, an unreadable declaration) `capabilities` is null and
/// the page keeps the settings enabled — the run check decides. Same login and CSRF protection
/// as the other /api routes (the security middleware covers every /api route).
/// </summary>
public static class WorkspaceParametersEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapWorkspaceParametersEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/workspace/parameters", (HttpContext context, StrategyWorkspace workspace,
            CompileService compile) =>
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
                var snapshot = workspace.SnapshotScoped(path);
                var references = StrategySemantics.AnalysisReferences(compile.RunAssemblyReferences);
                // The same Release configuration symbols the run build and its parameter gate use,
                // so the listing agrees with what a run would compile.
                var scan = WorkspaceParameters.Scan(snapshot, path, references,
                    WorkspaceBuildIdentity.Configuration);
                // Capabilities: only when the scan found the strategy, the engine reference set
                // exposes the attribute type, and any declaration read cleanly with the contract
                // version the catalog expects. Otherwise null — the settings stay enabled and the
                // run check decides. An attribute that is present but unreadable is null too, never
                // a not-declared mapping that would disable the fields as "not supported".
                IReadOnlyList<SettingCapability>? capabilities = null;
                if (scan.Reason == null && scan.ContractKnown && !scan.CapabilityUnreadable)
                {
                    var declarationUnreadable = scan.CapabilityVersion != null
                        && scan.CapabilityVersion != StrategyCatalog.P5GContractVersion;
                    if (!declarationUnreadable)
                    {
                        capabilities = StrategyCatalog.MapCapabilities(
                            scan.CapabilityVersion != null ? scan.CapabilityKeys : null,
                            contractKnown: true, fixedValues: null);
                    }
                }
                return Results.Json(new
                {
                    path,
                    sourceHash = SourceHash.Compute(snapshot[path]),
                    strategy = scan.StrategyTypeName,
                    reason = scan.Reason,
                    parameters = scan.Parameters,
                    capabilities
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
        return endpoints;
    }
}
