using Microsoft.AspNetCore.Http.Features;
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
    public const long MaxBodyBytes = 6_300_000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapBacktestsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/backtests", async (HttpContext context, RunCoordinator coordinator) =>
        {
            if (context.Request.ContentLength is { } bodyLength && bodyLength > MaxBodyBytes)
            {
                return Results.BadRequest(new { errors = new[] { new ValidationError("request", "Request body is too large.") } });
            }
            // Cap chunked requests (no Content-Length) at the server level, the way login does.
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { } bodySize
                && !bodySize.IsReadOnly)
            {
                bodySize.MaxRequestBodySize = MaxBodyBytes;
            }
            BacktestSettings settings;
            try
            {
                settings = await JsonSerializer.DeserializeAsync<BacktestSettings>(
                    context.Request.Body, Json, context.RequestAborted) ?? new BacktestSettings();
            }
            catch (BadHttpRequestException exception)
                when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                // Kestrel raises 413 when the feature cap is hit; surface the same 400 body as Content-Length.
                return Results.BadRequest(new { errors = new[] { new ValidationError("request", "Request body is too large.") } });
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
            catch (RunnerQuarantinedException quarantined)
            {
                return Results.Json(new { error = "runner-quarantined", code = quarantined.Code }, Json,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            catch (BuildUnverifiableException)
            {
                return Results.Json(new { error = "build-unverifiable" }, Json, statusCode: StatusCodes.Status409Conflict);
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
                return Results.Json(coordinator.Views(), Json);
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
                var view = coordinator.View(id);
                return view == null
                    ? Results.Json(new { error = "unknown-run" }, Json, statusCode: StatusCodes.Status404NotFound)
                    : Results.Json(view, Json);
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
                    CancelOutcome.PersistenceFault => Results.Json(new { error = FailureCodes.PersistenceFault }, Json,
                        statusCode: StatusCodes.Status503ServiceUnavailable),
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
            RunView view;
            try
            {
                view = coordinator.View(id);
                if (view == null)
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
                await StreamAsync(context, coordinator, id, view).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Headers are sent; the stream simply ends and the browser reconnects.
            }
            return Results.Empty;
        });

        return endpoints;
    }

    internal static IResult Failure(Exception exception) => exception switch
    {
        UnauthorizedAccessException => Results.Json(new { error = "path-rejected" }, Json,
            statusCode: StatusCodes.Status403Forbidden),
        RunnerUnavailableException => Results.Json(new { error = "runner-unavailable" }, Json,
            statusCode: StatusCodes.Status503ServiceUnavailable),
        _ => Results.Json(new { error = "run-unavailable" }, Json, statusCode: StatusCodes.Status500InternalServerError)
    };

    /// <summary>
    /// One connection: retained events after Last-Event-ID (with a gap frame when the ring dropped
    /// some), then live polling. Initial replay and live polling share one rule: when the projected
    /// run is terminal and no terminal event was sent, exactly one terminal frame is synthesized.
    /// </summary>
    private static async Task StreamAsync(HttpContext context, RunCoordinator coordinator, string id, RunView view)
    {
        await using var writer = new StreamWriter(context.Response.Body, new UTF8Encoding(false)) { AutoFlush = false };
        var lastId = 0L;
        if (long.TryParse(context.Request.Headers["Last-Event-ID"].ToString(), NumberStyles.None,
                CultureInfo.InvariantCulture, out var supplied))
        {
            lastId = supplied;
        }
        if (lastId > view.LastEventSequence)
        {
            // An id from the future (another run, a reset) restarts from what is retained.
            lastId = 0;
        }
        var cursor = new Cursor { LastId = lastId };
        var terminal = await WriteBatchAsync(writer, view, cursor).ConfigureAwait(false);
        await writer.FlushAsync(context.RequestAborted).ConfigureAwait(false);
        while (!terminal && !context.RequestAborted.IsCancellationRequested)
        {
            await Task.Delay(250, context.RequestAborted).ConfigureAwait(false);
            await coordinator.SeamAsync("sse-poll").ConfigureAwait(false);
            var current = coordinator.View(id);
            if (current == null)
            {
                break;
            }
            terminal = await WriteBatchAsync(writer, current, cursor).ConfigureAwait(false);
            await writer.FlushAsync(context.RequestAborted).ConfigureAwait(false);
        }
    }

    private sealed class Cursor
    {
        public long LastId { get; set; }
    }

    private static async Task<bool> WriteBatchAsync(StreamWriter writer, RunView view, Cursor cursor)
    {
        var fresh = view.Events.Where(item => item.Sequence > cursor.LastId).OrderBy(item => item.Sequence).ToArray();
        if (fresh.Length > 0 && fresh[0].Sequence > cursor.LastId + 1)
        {
            await writer.WriteAsync("event: gap\ndata: ").ConfigureAwait(false);
            await writer.WriteAsync(JsonSerializer.Serialize(new { from = cursor.LastId + 1, to = fresh[0].Sequence - 1 }, Json))
                .ConfigureAwait(false);
            await writer.WriteAsync("\n\n").ConfigureAwait(false);
        }
        var terminal = false;
        foreach (var item in fresh)
        {
            await WriteEventAsync(writer, item).ConfigureAwait(false);
            cursor.LastId = item.Sequence;
            terminal |= RunStatus.IsTerminal(item.Phase);
        }
        if (!terminal && RunStatus.IsTerminal(view.Status))
        {
            var code = view.Status == RunStatus.Completed ? "run-completed" : "run-" + view.FailureCode;
            await WriteEventAsync(writer, new RunEventView(Math.Max(cursor.LastId, view.LastEventSequence),
                view.CompletedUtc ?? DateTimeOffset.UtcNow, view.Status, "info", code,
                new Dictionary<string, long>())
            {
                FailureDetail = view.FailureDetail
            }).ConfigureAwait(false);
            terminal = true;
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
