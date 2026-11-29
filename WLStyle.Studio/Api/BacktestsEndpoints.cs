using System.Globalization;
using System.Text;
using System.Text.Json;
using QuantConnect.WLStyle.Studio.Backtests;

namespace QuantConnect.WLStyle.Studio.Api;

/// <summary>
/// Backtest start/status/cancel/event endpoints. Every response is a <see cref="RunView"/> projection
/// or a fixed error code; exceptions never reach the host's error pages.
/// </summary>
public static class BacktestsEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapBacktestsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/backtests", async (HttpContext context, RunCoordinator coordinator) =>
        {
            BacktestSettings settings;
            try
            {
                settings = await JsonSerializer.DeserializeAsync<BacktestSettings>(
                    context.Request.Body, Json, context.RequestAborted) ?? new BacktestSettings();
            }
            catch (Exception exception) when (exception is JsonException or NotSupportedException
                                               or InvalidOperationException or ArgumentException)
            {
                return Results.BadRequest(new { errors = new[] { new ValidationError("request", "Malformed JSON.") } });
            }
            try
            {
                var run = await coordinator.StartAsync(settings);
                return Results.Json(new { id = run.Id, status = run.Status, resultUrl = run.ResultUrl },
                    Json, statusCode: StatusCodes.Status202Accepted);
            }
            catch (SettingsRejectedException rejected)
            {
                return Results.BadRequest(new { errors = rejected.Errors });
            }
            catch (RunActiveException)
            {
                return Results.Json(new { error = "another-run-active" }, Json, statusCode: StatusCodes.Status409Conflict);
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
            catch (Exception)
            {
                return Results.Json(new { error = "run-not-created" }, Json,
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        });

        endpoints.MapGet("/api/runs", (RunCoordinator coordinator) =>
        {
            try
            {
                return Results.Json(coordinator.List().Select(RunView.From).ToArray(), Json);
            }
            catch (Exception)
            {
                return Results.Json(new { error = "runs-unavailable" }, Json,
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        });

        endpoints.MapGet("/api/runs/{id}", (string id, RunCoordinator coordinator) =>
        {
            try
            {
                var manifest = coordinator.Get(id);
                return manifest == null
                    ? Results.Json(new { error = "unknown-run" }, Json, statusCode: StatusCodes.Status404NotFound)
                    : Results.Json(RunView.From(manifest), Json);
            }
            catch (Exception exception)
            {
                return Failure(exception);
            }
        });

        endpoints.MapPost("/api/runs/{id}/cancel", (string id, RunCoordinator coordinator) =>
        {
            try
            {
                var result = coordinator.Cancel(id);
                return result.Outcome switch
                {
                    CancelOutcome.NotFound => Results.Json(new { error = "unknown-run" }, Json,
                        statusCode: StatusCodes.Status404NotFound),
                    CancelOutcome.AlreadyTerminal => Results.Json(new { error = "already-terminal", status = result.Status },
                        Json, statusCode: StatusCodes.Status409Conflict),
                    _ => Results.Json(new { accepted = true, status = RunStatus.Cancelled }, Json,
                        statusCode: StatusCodes.Status202Accepted)
                };
            }
            catch (Exception exception)
            {
                return Failure(exception);
            }
        });

        endpoints.MapGet("/api/runs/{id}/events", async (string id, HttpContext context, RunCoordinator coordinator) =>
        {
            RunManifest manifest;
            try
            {
                manifest = coordinator.Get(id);
                if (manifest == null)
                {
                    return Results.Json(new { error = "unknown-run" }, Json, statusCode: StatusCodes.Status404NotFound);
                }
            }
            catch (Exception exception)
            {
                return Failure(exception);
            }

            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
            context.Response.Headers["X-Accel-Buffering"] = "no";
            try
            {
                await StreamAsync(context, coordinator, id, manifest).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException
                                               or JsonException or InvalidDataException
                                               or UnauthorizedAccessException)
            {
                // Headers are sent; the stream simply ends and the browser reconnects.
            }
            return Results.Empty;
        });

        return endpoints;
    }

    private static IResult Failure(Exception exception) => exception switch
    {
        UnauthorizedAccessException => Results.Json(new { error = "path-rejected" }, Json,
            statusCode: StatusCodes.Status403Forbidden),
        RunnerUnavailableException => Results.Json(new { error = "runner-unavailable" }, Json,
            statusCode: StatusCodes.Status503ServiceUnavailable),
        _ => Results.Json(new { error = "run-unavailable" }, Json, statusCode: StatusCodes.Status500InternalServerError)
    };

    private static async Task StreamAsync(HttpContext context, RunCoordinator coordinator, string id, RunManifest manifest)
    {
        await using var writer = new StreamWriter(context.Response.Body, new UTF8Encoding(false)) { AutoFlush = false };
        var lastId = 0L;
        if (long.TryParse(context.Request.Headers["Last-Event-ID"].ToString(), NumberStyles.None,
                CultureInfo.InvariantCulture, out var supplied))
        {
            lastId = supplied;
        }
        if (lastId > manifest.LastEventSequence)
        {
            // An id from the future (another run, a reset) restarts from what is retained.
            lastId = 0;
        }
        var terminal = await WriteFreshAsync(writer, manifest, ref lastId).ConfigureAwait(false);
        if (!terminal && RunStatus.IsTerminal(manifest.Status))
        {
            // A reconnect after the terminal event receives one explicit terminal frame and closes.
            var view = RunView.From(manifest);
            var code = view.Status == RunStatus.Completed ? "run-completed" : "run-" + RunView.SafeFailureCode(view.FailureCode);
            await WriteEventAsync(writer, new RunEventView(Math.Max(lastId, view.LastEventSequence),
                manifest.CompletedUtc ?? DateTimeOffset.UtcNow, view.Status, "info", code,
                new Dictionary<string, long>())).ConfigureAwait(false);
            terminal = true;
        }
        await writer.FlushAsync(context.RequestAborted).ConfigureAwait(false);
        while (!terminal && !context.RequestAborted.IsCancellationRequested)
        {
            await Task.Delay(250, context.RequestAborted).ConfigureAwait(false);
            var current = coordinator.Get(id);
            if (current == null)
            {
                break;
            }
            terminal = await WriteFreshAsync(writer, current, ref lastId).ConfigureAwait(false);
            await writer.FlushAsync(context.RequestAborted).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Writes retained events after <paramref name="lastId"/>. When the ring has already dropped
    /// some of them, an explicit gap frame names the missing sequence range first.
    /// </summary>
    private static Task<bool> WriteFreshAsync(StreamWriter writer, RunManifest manifest, ref long lastId)
    {
        var events = (manifest.Events ?? new List<RunEvent>()).Where(item => item != null)
            .OrderBy(item => item.Sequence).ToArray();
        var from = lastId;
        var fresh = events.Where(item => item.Sequence > from).ToArray();
        var gapFrom = lastId + 1;
        var gapTo = fresh.Length > 0 ? fresh[0].Sequence - 1 : 0;
        var terminal = fresh.Any(item => RunStatus.IsTerminal(item.Phase));
        if (fresh.Length > 0)
        {
            lastId = fresh[^1].Sequence;
        }
        return WriteBatchAsync(writer, gapTo >= gapFrom ? (gapFrom, gapTo) : null, fresh, terminal);
    }

    private static async Task<bool> WriteBatchAsync(StreamWriter writer, (long From, long To)? gap,
        RunEvent[] fresh, bool terminal)
    {
        if (gap != null)
        {
            await writer.WriteAsync("event: gap\ndata: ").ConfigureAwait(false);
            await writer.WriteAsync(JsonSerializer.Serialize(new { from = gap.Value.From, to = gap.Value.To }, Json))
                .ConfigureAwait(false);
            await writer.WriteAsync("\n\n").ConfigureAwait(false);
        }
        foreach (var item in fresh)
        {
            await WriteEventAsync(writer, RunView.Event(item)).ConfigureAwait(false);
        }
        return terminal;
    }

    private static async Task WriteEventAsync(StreamWriter writer, RunEventView item)
    {
        await writer.WriteAsync("id: ").ConfigureAwait(false);
        await writer.WriteAsync(item.Sequence.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
        await writer.WriteAsync("\nevent: ").ConfigureAwait(false);
        await writer.WriteAsync(RunStatus.IsTerminal(item.Phase) ? "terminal" : "phase").ConfigureAwait(false);
        await writer.WriteAsync("\ndata: ").ConfigureAwait(false);
        await writer.WriteAsync(JsonSerializer.Serialize(item, Json)).ConfigureAwait(false);
        await writer.WriteAsync("\n\n").ConfigureAwait(false);
    }
}
