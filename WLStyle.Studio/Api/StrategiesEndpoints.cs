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
            var strategies = coordinator.Catalog.List();
            return strategies.Count == 0
                ? Results.Json(new { error = "Strategy catalog unavailable." },
                    statusCode: StatusCodes.Status503ServiceUnavailable)
                : Results.Json(strategies, Json);
        });

        endpoints.MapGet("/api/strategies/{typeName}", (string typeName, RunCoordinator coordinator) =>
        {
            var descriptor = coordinator.Catalog.Find(typeName);
            return descriptor == null
                ? Results.NotFound(new { error = "Unknown strategy.", typeName })
                : Results.Json(descriptor, Json);
        });
        return endpoints;
    }
}
