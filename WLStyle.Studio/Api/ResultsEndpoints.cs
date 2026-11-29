using System.Globalization;
using System.Text.Json;
using QuantConnect.WLStyle.Studio.ResultImport;
using Contract = WLStyle.Studio.Contracts;

namespace QuantConnect.WLStyle.Studio.Api;

/// <summary>Read-only results API. All imports are resolved through the configured results root.</summary>
public static class ResultsEndpoints
{
    public const int DefaultLimit = 100;
    public const int MaxLimit = 200;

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
                return Results.Json(new { error = "Invalid results root." }, statusCode: StatusCodes.Status403Forbidden);
            }
        });

        endpoints.MapGet("/api/results/{id}", (string id, ResultImporter importer) =>
        {
            try
            {
                return Results.Json(importer.Import(id), json);
            }
            catch (UnauthorizedAccessException)
            {
                return Results.Json(new { error = "Path rejected." }, statusCode: StatusCodes.Status403Forbidden);
            }
            catch (Exception exception) when (exception is ResultImportException
                                              or JsonException
                                              or FormatException
                                              or IOException
                                              or ArgumentException)
            {
                return Results.BadRequest(new { error = "Unable to import result.", id });
            }
        });

        endpoints.MapGet("/api/results/{id}/curve",
            (string id, ResultImporter importer, HttpContext context, string offset = null, string limit = null) =>
            {
                if (!TryImport(id, importer, out var document, out var error))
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
            (string id, ResultImporter importer, HttpContext context, string offset = null, string limit = null) =>
            {
                if (!TryImport(id, importer, out var document, out var error))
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

        return endpoints;
    }

    private static IResult Unavailable(string section, string reason) =>
        Results.Json(new { error = "unavailable", section, reason }, statusCode: StatusCodes.Status404NotFound);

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
        string id, ResultImporter importer, out Contract.StudioResultDocument document, out IResult error)
    {
        try
        {
            document = importer.Import(id);
            error = null;
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            document = null;
            error = Results.Json(new { error = "Path rejected." }, statusCode: StatusCodes.Status403Forbidden);
            return false;
        }
        catch (Exception exception) when (exception is ResultImportException
                                          or JsonException
                                          or FormatException
                                          or IOException
                                          or ArgumentException)
        {
            document = null;
            error = Results.BadRequest(new { error = "Unable to import result.", id });
            return false;
        }
    }
}
