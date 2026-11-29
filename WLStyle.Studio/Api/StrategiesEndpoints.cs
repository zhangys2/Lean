using System.Text.Json;
using Microsoft.Extensions.Configuration;
using QuantConnect.WLStyle.Studio.Backtests;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Api;

/// <summary>Read-only catalog of supported strategies. No arbitrary DLL paths are accepted.</summary>
public static class StrategiesEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapStrategiesEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/strategies", (
            StudioRootPaths roots, RootedPathResolver resolver, IConfiguration configuration) =>
        {
            var catalog = Catalog(roots, resolver, configuration);
            var strategies = catalog.List();
            return strategies.Count == 0
                ? Results.Json(new { error = "Strategy catalog unavailable: no WLStyle strategies in the configured build." },
                    statusCode: StatusCodes.Status503ServiceUnavailable)
                : Results.Json(strategies, Json);
        });

        endpoints.MapGet("/api/strategies/{typeName}", (
            string typeName, StudioRootPaths roots, RootedPathResolver resolver, IConfiguration configuration) =>
        {
            var descriptor = Catalog(roots, resolver, configuration).Find(typeName);
            return descriptor == null
                ? Results.NotFound(new { error = "Unknown strategy.", typeName })
                : Results.Json(descriptor, Json);
        });

        return endpoints;
    }

    private static StrategyCatalog Catalog(
        StudioRootPaths roots, RootedPathResolver resolver, IConfiguration configuration) =>
        new(roots, resolver, BacktestRunOptions.Load(configuration));
}
