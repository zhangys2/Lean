using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using QuantConnect.WLStyle.Studio.ResultImport;
using Contract = WLStyle.Studio.Contracts;

namespace QuantConnect.WLStyle.Studio.Api;

/// <summary>Read-only results API. All imports are resolved through the configured results root.</summary>
public static class ResultsEndpoints
{
    public const int DefaultLimit = 100;
    public const int MaxLimit = 200;
    public const int MaxReflectedIdLength = 128;

    public static IEndpointRouteBuilder MapResultsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        endpoints.MapGet("/api/results", (ResultImporter importer) =>
        {
            try
            {
                return Results.Json(importer.List(), json);
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or ArgumentException)
            {
                return Results.BadRequest(new { error = "Invalid results root." });
            }
        });

        endpoints.MapGet("/api/results/{id}",
            (string id, ResultImporter importer, ILoggerFactory loggerFactory) =>
            {
                var logger = loggerFactory.CreateLogger(nameof(ResultsEndpoints));
                try
                {
                    if (!importer.IsPublishedResult(id))
                    {
                        return NotFound(id);
                    }
                    return Results.Json(importer.Import(id), json);
                }
                catch (UnauthorizedAccessException)
                {
                    return RejectedPath(id);
                }
                catch (ResultNotFoundException)
                {
                    return NotFound(id);
                }
                catch (ResultLimitException exception)
                {
                    return LimitRejected(id, exception);
                }
                catch (Exception exception) when (exception is ResultImportException
                                                  or JsonException
                                                  or FormatException
                                                  or IOException
                                                  or ArgumentException)
                {
                    return BadImport(id, exception, logger);
                }
            });

        endpoints.MapGet("/api/results/{id}/curve",
            (string id, ResultImporter importer, HttpContext context, ILoggerFactory loggerFactory,
                string offset = null, string limit = null) =>
            {
                var logger = loggerFactory.CreateLogger(nameof(ResultsEndpoints));
                if (!TryImport(id, importer, logger, out var document, out var error))
                {
                    return error;
                }
                var section = document.ScoreCard.EquityAndDrawdownCurve;
                if (section.Availability != "available" || section.Value == null)
                {
                    return Unavailable("equityAndDrawdownCurve", section.Reason);
                }
                if (!TryRange(offset, limit, section.Value.Count, out var start, out var count, out var rangeError))
                {
                    return rangeError;
                }
                context.Response.Headers["X-Total-Count"] = section.Value.Count.ToString(CultureInfo.InvariantCulture);
                context.Response.Headers["X-Limit"] = count.ToString(CultureInfo.InvariantCulture);
                context.Response.Headers["X-Offset"] = start.ToString(CultureInfo.InvariantCulture);
                context.Response.Headers["X-Availability"] = section.Availability;
                return Results.Json(section.Value.Skip(start).Take(count).ToArray(), json);
            });

        endpoints.MapGet("/api/results/{id}/trades",
            (string id, ResultImporter importer, HttpContext context, ILoggerFactory loggerFactory,
                string offset = null, string limit = null) =>
            {
                var logger = loggerFactory.CreateLogger(nameof(ResultsEndpoints));
                if (!TryImport(id, importer, logger, out var document, out var error))
                {
                    return error;
                }
                var section = document.ScoreCard.ClosedTrades;
                if (section.Availability != "available" || section.Value == null)
                {
                    return Unavailable("closedTrades", section.Reason);
                }
                if (!TryRange(offset, limit, section.Value.Count, out var start, out var count, out var rangeError))
                {
                    return rangeError;
                }
                context.Response.Headers["X-Total-Count"] = section.Value.Count.ToString(CultureInfo.InvariantCulture);
                context.Response.Headers["X-Limit"] = count.ToString(CultureInfo.InvariantCulture);
                context.Response.Headers["X-Offset"] = start.ToString(CultureInfo.InvariantCulture);
                context.Response.Headers["X-Availability"] = section.Availability;
                return Results.Json(section.Value.Skip(start).Take(count).ToArray(), json);
            });

        endpoints.MapGet("/api/results/{id}/charts",
            (string id, StudioChartReader charts, ILoggerFactory loggerFactory) =>
            {
                var logger = loggerFactory.CreateLogger(nameof(ResultsEndpoints));
                try
                {
                    var list = charts.List(id);
                    return Results.Json(new
                    {
                        availability = list.Availability,
                        reason = list.Reason,
                        symbols = list.Symbols.Select(entry => new
                        {
                            key = entry.Key,
                            symbol = entry.Symbol,
                            symbolId = entry.SymbolId,
                            status = entry.Status,
                            sizeBytes = entry.SizeBytes,
                            reason = entry.Reason
                        }).ToArray()
                    }, json);
                }
                catch (UnauthorizedAccessException)
                {
                    return RejectedPath(id);
                }
                catch (ResultNotFoundException)
                {
                    return NotFound(id);
                }
                catch (ResultLimitException exception)
                {
                    return LimitRejected(id, exception);
                }
                catch (Exception exception) when (exception is ResultImportException
                                                  or JsonException
                                                  or FormatException
                                                  or IOException
                                                  or ArgumentException)
                {
                    return BadImport(id, exception, logger);
                }
            });

        endpoints.MapGet("/api/results/{id}/charts/{symbol}",
            (string id, string symbol, StudioChartReader charts, ILoggerFactory loggerFactory) =>
            {
                var logger = loggerFactory.CreateLogger(nameof(ResultsEndpoints));
                if (!StudioChartReader.IsSafeSymbolKey(symbol))
                {
                    return RejectedPath(id);
                }
                try
                {
                    using var document = charts.Open(id, symbol);
                    // Return the stored artifact text as JSON (schema already validated).
                    return Results.Content(document.RootElement.GetRawText(), "application/json");
                }
                catch (UnauthorizedAccessException)
                {
                    return RejectedPath(id);
                }
                catch (ResultNotFoundException exception)
                {
                    return Unavailable(StudioChartReader.SectionName, exception.Message);
                }
                catch (ResultLimitException exception)
                {
                    return LimitRejected(id, exception);
                }
                catch (Exception exception) when (exception is ResultImportException
                                                  or JsonException
                                                  or FormatException
                                                  or IOException
                                                  or ArgumentException)
                {
                    return BadImport(id, exception, logger);
                }
            });

        return endpoints;
    }

    private static IResult Unavailable(string section, string reason) =>
        Results.Json(new { error = "unavailable", section, reason }, statusCode: StatusCodes.Status404NotFound);

    private static IResult RejectedPath(string id) => Results.BadRequest(WithId(new
    {
        error = "Path rejected.",
        reason = "Path rejected."
    }, id));

    private static IResult NotFound(string id) =>
        Results.Json(WithId(new { error = "not found" }, id),
            statusCode: StatusCodes.Status404NotFound);

    private static IResult LimitRejected(string id, ResultLimitException exception) =>
        Results.Json(WithId(new { error = "unavailable", reason = exception.Message }, id),
            statusCode: StatusCodes.Status404NotFound);

    private static IResult BadImport(string id, Exception exception, ILogger logger)
    {
        // Framework/I/O messages can carry absolute paths. Log the detail server-side only; the
        // wire body carries a single importer-owned, generic reason.
        logger.LogError(exception, "Result import failed for id {ResultId}", id);
        return Results.BadRequest(WithId(new { error = "Unable to import result.", reason = "import failed" }, id));
    }

    /// <summary>Echo the id only when it is short and contains no path or markup characters.</summary>
    private static Dictionary<string, object> WithId<T>(T payload, string id, string reason = null)
    {
        var body = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var property in typeof(T).GetProperties())
        {
            body[property.Name] = property.GetValue(payload);
        }
        if (reason != null)
        {
            body["reason"] = reason;
        }
        if (IsSafeId(id))
        {
            body["id"] = id;
        }
        return body;
    }

    public static bool IsSafeId(string id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > MaxReflectedIdLength)
        {
            return false;
        }
        foreach (var character in id)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-'))
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryRange(
        string offset, string limit, int total, out int start, out int count, out IResult error)
    {
        start = 0;
        count = DefaultLimit;
        error = null;
        if (offset != null)
        {
            if (!int.TryParse(offset, NumberStyles.None, CultureInfo.InvariantCulture, out start) || start < 0)
            {
                error = Results.BadRequest(new { error = "offset must be a non-negative integer." });
                return false;
            }
        }
        if (limit != null)
        {
            if (!int.TryParse(limit, NumberStyles.None, CultureInfo.InvariantCulture, out var requested) || requested < 1)
            {
                error = Results.BadRequest(new { error = "limit must be a positive integer." });
                return false;
            }
            count = Math.Clamp(requested, 1, MaxLimit);
        }
        count = Math.Clamp(count, 1, MaxLimit);
        if (start > total)
        {
            start = total;
        }
        return true;
    }

    private static bool TryImport(
        string id, ResultImporter importer, ILogger logger,
        out Contract.StudioResultDocument document, out IResult error)
    {
        if (!importer.IsPublishedResult(id))
        {
            document = null;
            error = NotFound(id);
            return false;
        }
        try
        {
            document = importer.Import(id);
            error = null;
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            document = null;
            error = RejectedPath(id);
            return false;
        }
        catch (ResultNotFoundException)
        {
            document = null;
            error = NotFound(id);
            return false;
        }
        catch (ResultLimitException exception)
        {
            document = null;
            error = LimitRejected(id, exception);
            return false;
        }
        catch (Exception exception) when (exception is ResultImportException
                                          or JsonException
                                          or FormatException
                                          or IOException
                                          or ArgumentException)
        {
            document = null;
            error = BadImport(id, exception, logger);
            return false;
        }
    }
}
