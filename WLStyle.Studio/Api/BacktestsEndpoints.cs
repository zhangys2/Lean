using System.Text;
using System.Text.Json;
using QuantConnect.WLStyle.Studio.Backtests;

namespace QuantConnect.WLStyle.Studio.Api;

/// <summary>Backtest start/status/cancel/event endpoints. Browser payloads contain allowlisted codes only.</summary>
public static class BacktestsEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int ReplayLimit = 50;

    public static IEndpointRouteBuilder MapBacktestsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/backtests", async (
            HttpContext context, RunCoordinator coordinator) =>
        {
            BacktestSettings settings;
            try
            {
                settings = await JsonSerializer.DeserializeAsync<BacktestSettings>(
                    context.Request.Body, Json, context.RequestAborted) ?? new BacktestSettings();
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { errors = new[] { new ValidationError("request", "Malformed JSON.") } });
            }

            var descriptor = coordinator.Catalog.Find(settings.Strategy);
            var errors = BacktestValidation.Validate(settings, descriptor, coordinator.Resolver);
            if (errors.Count != 0)
            {
                return Results.BadRequest(new { errors });
            }
            try
            {
                var manifest = coordinator.Start(settings);
                return Results.Json(new { id = manifest.Id, status = manifest.Status, resultUrl = manifest.ResultUrl },
                    Json, statusCode: StatusCodes.Status202Accepted);
            }
            catch (InvalidOperationException)
            {
                return Results.Conflict(new { error = "another-run-active" });
            }
            catch (ArgumentException)
            {
                return Results.BadRequest(new { errors = new[] { new ValidationError("request", "settings-rejected") } });
            }
            catch (Exception)
            {
                return Results.Json(new { error = "run-not-created" }, statusCode: StatusCodes.Status500InternalServerError);
            }
        });

        endpoints.MapGet("/api/runs", (RunCoordinator coordinator) => Results.Json(coordinator.List(), Json));

        endpoints.MapGet("/api/runs/{id}", (string id, RunCoordinator coordinator) =>
        {
            try
            {
                var manifest = coordinator.Get(id);
                return manifest == null
                    ? Results.NotFound(new { error = "unknown-run" })
                    : Results.Json(manifest, Json);
            }
            catch (UnauthorizedAccessException)
            {
                return Results.Json(new { error = "path-rejected" }, statusCode: StatusCodes.Status403Forbidden);
            }
        });

        endpoints.MapPost("/api/runs/{id}/cancel", (string id, RunCoordinator coordinator) =>
        {
            try
            {
                var outcome = coordinator.Cancel(id);
                if (outcome == CancelOutcome.NotFound)
                {
                    return Results.NotFound(new { error = "unknown-run" });
                }
                if (outcome == CancelOutcome.AlreadyTerminal)
                {
                    return Results.Json(new
                    {
                        error = "already-terminal",
                        status = coordinator.Get(id)?.Status ?? RunStatus.Completed
                    }, Json, statusCode: StatusCodes.Status409Conflict);
                }
                return Results.Json(new { accepted = true, status = RunStatus.Cancelled },
                    Json, statusCode: StatusCodes.Status202Accepted);
            }
            catch (UnauthorizedAccessException)
            {
                return Results.Json(new { error = "path-rejected" }, statusCode: StatusCodes.Status403Forbidden);
            }
        });

        endpoints.MapGet("/api/runs/{id}/events", async (
            string id, HttpContext context, RunCoordinator coordinator) =>
        {
            RunManifest manifest;
            try
            {
                manifest = coordinator.Get(id);
                if (manifest == null)
                {
                    return Results.NotFound(new { error = "unknown-run" });
                }
            }
            catch (UnauthorizedAccessException)
            {
                return Results.Json(new { error = "path-rejected" }, statusCode: StatusCodes.Status403Forbidden);
            }

            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
            context.Response.Headers["X-Accel-Buffering"] = "no";
            await using var writer = new StreamWriter(context.Response.Body, new UTF8Encoding(false)) { AutoFlush = false };
            var lastId = 0L;
            if (long.TryParse(context.Request.Headers["Last-Event-ID"].ToString(), out var supplied))
            {
                lastId = supplied;
            }
            var events = coordinator.Events(id);
            var replay = lastId > 0
                ? events.Where(item => item.Sequence > lastId).ToArray()
                : events.TakeLast(ReplayLimit).ToArray();
            if (lastId > 0 && replay.Length == 0 && events.Count > 0 && events[^1].Sequence < lastId)
            {
                replay = events.TakeLast(ReplayLimit).ToArray();
            }
            var terminal = false;
            foreach (var item in replay)
            {
                await WriteEventAsync(writer, item).ConfigureAwait(false);
                lastId = item.Sequence;
                if (RunStatus.IsTerminal(item.Phase))
                {
                    terminal = true;
                }
            }
            if (!terminal && RunStatus.IsTerminal(manifest.Status))
            {
                // A reconnect after completion receives one explicit terminal frame and closes.
                var code = manifest.Status == RunStatus.Completed
                    ? "run-completed"
                    : "run-" + (string.IsNullOrEmpty(manifest.FailureCode) ? "unknown-error" : manifest.FailureCode);
                await WriteEventAsync(writer, new RunEvent(lastId + 1,
                    manifest.CompletedUtc ?? DateTimeOffset.UtcNow, manifest.Status, "info", code,
                    new Dictionary<string, long>())).ConfigureAwait(false);
                terminal = true;
            }
            await writer.FlushAsync(context.RequestAborted).ConfigureAwait(false);
            while (!terminal && !context.RequestAborted.IsCancellationRequested)
            {
                var fresh = coordinator.Events(id).Where(item => item.Sequence > lastId).ToArray();
                foreach (var item in fresh)
                {
                    await WriteEventAsync(writer, item).ConfigureAwait(false);
                    lastId = item.Sequence;
                    if (RunStatus.IsTerminal(item.Phase))
                    {
                        terminal = true;
                    }
                }
                await writer.FlushAsync(context.RequestAborted).ConfigureAwait(false);
                if (terminal)
                {
                    break;
                }
                try
                {
                    await Task.Delay(250, context.RequestAborted).ConfigureAwait(false);
                }
                catch (TaskCanceledException)
                {
                    break;
                }
            }
            return Results.Empty;
        });

        return endpoints;
    }

    private static async Task WriteEventAsync(StreamWriter writer, RunEvent item)
    {
        await writer.WriteAsync("id: ").ConfigureAwait(false);
        await writer.WriteAsync(item.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false);
        await writer.WriteAsync("\nevent: ").ConfigureAwait(false);
        await writer.WriteAsync(RunStatus.IsTerminal(item.Phase) ? "terminal" : "phase").ConfigureAwait(false);
        await writer.WriteAsync("\ndata: ").ConfigureAwait(false);
        await writer.WriteAsync(JsonSerializer.Serialize(item, Json)).ConfigureAwait(false);
        await writer.WriteAsync("\n\n").ConfigureAwait(false);
    }
}
