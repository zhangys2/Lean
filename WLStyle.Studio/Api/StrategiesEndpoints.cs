using System.Text.Json;
using QuantConnect.WLStyle.Studio.Backtests;

namespace QuantConnect.WLStyle.Studio.Api;

/// <summary>Read-only catalog with per-strategy capabilities; no arbitrary DLL paths are accepted.</summary>
public static class StrategiesEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapStrategiesEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/strategies", (RunCoordinator coordinator) =>
        {
            try
            {
                var strategies = coordinator.Catalog.List();
                return strategies.Count == 0
                    ? Unavailable()
                    : Results.Json(strategies, Json);
            }
            catch (Exception)
            {
                return Unavailable();
            }
        });

        endpoints.MapGet("/api/strategies/{typeName}", (string typeName, RunCoordinator coordinator) =>
        {
            try
            {
                var descriptor = coordinator.Catalog.Find(typeName);
                return descriptor == null
                    ? Results.Json(new { error = "unknown-strategy" }, Json, statusCode: StatusCodes.Status404NotFound)
                    : Results.Json(descriptor, Json);
            }
            catch (Exception)
            {
                return Unavailable();
            }
        });
        return endpoints;
    }

    private static IResult Unavailable() =>
        Results.Json(new { error = "catalog-unavailable" }, Json, statusCode: StatusCodes.Status503ServiceUnavailable);
}
