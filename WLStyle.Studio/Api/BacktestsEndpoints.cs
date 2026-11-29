using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using QuantConnect.WLStyle.Studio.Backtests;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Api;

/// <summary>Backtest start/status/cancel/event endpoints. Mutating routes are covered by the A1
/// origin + CSRF middleware; every path is resolved through the A1 RootedPathResolver.</summary>
public static class BacktestsEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapBacktestsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/backtests", async (
            HttpContext context, StudioRootPaths roots, RootedPathResolver resolver,
            IConfiguration configuration) =>
        {
            BacktestSettings settings;
            try
            {
                settings = await JsonSerializer.DeserializeAsync<BacktestSettings>(
                    context.Request.Body, Json, context.RequestAborted)
                           ?? new BacktestSettings();
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { errors = new[] { new ValidationError("request", "Malformed JSON.") } });
            }

            var options = BacktestRunOptions.Load(configuration);
            var catalog = new StrategyCatalog(roots, resolver, options);
            var errors = BacktestValidation.Validate(settings, catalog, resolver);
            if (errors.Count != 0)
            {
                return Results.BadRequest(new { errors });
            }

            try
            {
                var manifest = RunCoordinatorRegistry.For(roots, resolver, options).Start(settings);
                return Results.Json(new
                {
                    id = manifest.Id,
                    status = manifest.Status,
                    resultUrl = manifest.ResultUrl
                }, Json, statusCode: StatusCodes.Status202Accepted);
            }
            catch (InvalidOperationException exception)
            {
                return Results.Conflict(new { error = exception.Message });
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new { errors = new[] { new ValidationError("request", exception.Message) } });
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
            {
                return Results.Json(new { error = "Run could not be created." },
                    statusCode: StatusCodes.Status403Forbidden);
            }
        });

        endpoints.MapGet("/api/runs", (
            StudioRootPaths roots, RootedPathResolver resolver, IConfiguration configuration) =>
            Results.Json(RunCoordinatorRegistry.For(roots, resolver,
                BacktestRunOptions.Load(configuration)).List(), Json));

        endpoints.MapGet("/api/runs/{id}", (
            string id, StudioRootPaths roots, RootedPathResolver resolver, IConfiguration configuration) =>
        {
            try
            {
                var manifest = RunCoordinatorRegistry.For(roots, resolver,
                    BacktestRunOptions.Load(configuration)).Get(id);
                return manifest == null
                    ? Results.NotFound(new { error = "Unknown run.", id })
                    : Results.Json(manifest, Json);
            }
            catch (UnauthorizedAccessException)
            {
                return Results.Json(new { error = "Path rejected." }, statusCode: StatusCodes.Status403Forbidden);
            }
        });

        endpoints.MapPost("/api/runs/{id}/cancel", (
            string id, StudioRootPaths roots, RootedPathResolver resolver, IConfiguration configuration) =>
        {
            var coordinator = RunCoordinatorRegistry.For(roots, resolver, BacktestRunOptions.Load(configuration));
            try
            {
                if (!coordinator.Cancel(id))
                {
                    return Results.NotFound(new { error = "Unknown run.", id });
                }
                var manifest = coordinator.Get(id);
                return Results.Json(new
                {
                    id,
                    status = manifest?.Status ?? RunStatus.Cancelled,
                    accepted = true
                }, Json, statusCode: StatusCodes.Status202Accepted);
            }
            catch (UnauthorizedAccessException)
            {
                return Results.Json(new { error = "Path rejected." }, statusCode: StatusCodes.Status403Forbidden);
            }
        });

        endpoints.MapGet("/api/runs/{id}/events", async (
            string id, HttpContext context, StudioRootPaths roots, RootedPathResolver resolver,
            IConfiguration configuration) =>
        {
            var coordinator = RunCoordinatorRegistry.For(roots, resolver, BacktestRunOptions.Load(configuration));
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
            context.Response.Headers["X-Accel-Buffering"] = "no";
            await using var writer = new StreamWriter(context.Response.Body, new UTF8Encoding(false)) { AutoFlush = false };
            var index = 0;
            var heartbeat = 0;
            while (!context.RequestAborted.IsCancellationRequested)
            {
                IReadOnlyList<RunEvent> events;
                try
                {
                    events = coordinator.Events(id);
                }
                catch (UnauthorizedAccessException)
                {
                    break;
                }
                foreach (var item in events.Skip(index))
                {
                    await writer.WriteAsync("data: ");
                    await writer.WriteAsync(JsonSerializer.Serialize(item, Json));
                    await writer.WriteAsync("\n\n");
                    index++;
                }
                if (events.Count < index)
                {
                    index = events.Count;
                }
                if (++heartbeat % 20 == 0)
                {
                    await writer.WriteAsync(": heartbeat\n\n");
                }
                await writer.FlushAsync(context.RequestAborted);
                try
                {
                    await Task.Delay(300, context.RequestAborted);
                }
                catch (TaskCanceledException)
                {
                    break;
                }
            }
        });

        return endpoints;
    }
}
