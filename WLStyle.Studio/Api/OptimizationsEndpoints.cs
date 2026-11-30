using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.OptimizerImport;
using QuantConnect.WLStyle.Studio.ResultImport;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Api;

/// <summary>
/// GET-only optimizer import endpoints. They never start an optimization and never write to a
/// result folder. The host must call <see cref="MapOptimizationsEndpoints"/> once.
/// </summary>
public static class OptimizationsEndpoints
{
    public const int DefaultLimit = 100;
    public const int MaxLimit = 200;

    public static IEndpointRouteBuilder MapOptimizationsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        endpoints.MapGet("/api/optimizations", (StudioRootPaths roots, RootedPathResolver resolver,
            IConfiguration configuration) =>
        {
            var importer = Create(roots, resolver, configuration);
            try
            {
                return Results.Json(importer.List(), json);
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or ArgumentException)
            {
                return Results.BadRequest(new { error = "Invalid results root." });
            }
        });

        endpoints.MapGet("/api/optimizations/{id}", (string id, StudioRootPaths roots,
            RootedPathResolver resolver, IConfiguration configuration) =>
        {
            var importer = Create(roots, resolver, configuration);
            try
            {
                return Results.Json(importer.ImportMetadata(id), json);
            }
            catch (UnauthorizedAccessException)
            {
                return RejectedPath(id);
            }
            catch (OptimizerUnavailableException exception)
            {
                return Unavailable(exception.Section, exception.Reason, id);
            }
            catch (ResultNotFoundException)
            {
                return NotFound(id);
            }
            catch (ResultLimitException exception)
            {
                return Unavailable("optimizerTable", exception.Message, id);
            }
            catch (Exception exception) when (exception is ResultImportException
                                              or JsonException
                                              or FormatException
                                              or IOException
                                              or ArgumentException)
            {
                return BadImport(id);
            }
        });

        endpoints.MapGet("/api/optimizations/{id}/table", (string id, HttpContext context,
            StudioRootPaths roots, RootedPathResolver resolver, IConfiguration configuration,
            string offset = null, string limit = null) =>
        {
            var importer = Create(roots, resolver, configuration);
            if (!TryPaging(offset, limit, out var start, out var count, out var rangeError))
            {
                return rangeError;
            }
            OptimizerPage page;
            try
            {
                page = importer.ImportPage(id, start, count);
            }
            catch (UnauthorizedAccessException)
            {
                return RejectedPath(id);
            }
            catch (OptimizerUnavailableException exception)
            {
                return Unavailable(exception.Section, exception.Reason, id);
            }
            catch (ResultNotFoundException)
            {
                return NotFound(id);
            }
            catch (ResultLimitException exception)
            {
                return Unavailable("optimizerTable", exception.Message, id);
            }
            catch (Exception exception) when (exception is ResultImportException
                                              or JsonException
                                              or FormatException
                                              or IOException
                                              or ArgumentException)
            {
                return BadImport(id);
            }

            context.Response.Headers["X-Total-Count"] = page.Total.ToString(CultureInfo.InvariantCulture);
            context.Response.Headers["X-Limit"] = page.Limit.ToString(CultureInfo.InvariantCulture);
            context.Response.Headers["X-Offset"] = page.Offset.ToString(CultureInfo.InvariantCulture);
            return Results.Json(page.Rows, json);
        });

        return endpoints;
    }

    private static OptimizerImporter Create(StudioRootPaths roots, RootedPathResolver resolver,
        IConfiguration configuration) => new(roots, resolver, configuration);

    private static IResult Unavailable(string section, string reason, string id) =>
        Results.Json(WithId(new { error = "unavailable", section, reason }, id),
            statusCode: StatusCodes.Status404NotFound);

    private static IResult RejectedPath(string id) => Results.BadRequest(WithId(new
    {
        error = "Path rejected.",
        reason = "Path rejected."
    }, id));

    private static IResult NotFound(string id) =>
        Results.Json(WithId(new { error = "not found" }, id), statusCode: StatusCodes.Status404NotFound);

    private static IResult BadImport(string id) =>
        Results.BadRequest(WithId(new { error = "Unable to import optimizer output.", reason = "import failed" }, id));

    private static Dictionary<string, object> WithId<T>(T payload, string id)
    {
        var body = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var property in typeof(T).GetProperties())
        {
            body[property.Name] = property.GetValue(payload);
        }
        if (ResultsEndpoints.IsSafeId(id))
        {
            body["id"] = id;
        }
        return body;
    }

    private static bool TryPaging(string offset, string limit, out int start, out int count, out IResult error)
    {
        start = 0;
        count = DefaultLimit;
        error = null;
        if (offset != null && (!int.TryParse(offset, NumberStyles.None, CultureInfo.InvariantCulture, out start)
                               || start < 0))
        {
            error = Results.BadRequest(new { error = "offset must be a non-negative integer." });
            return false;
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
        return true;
    }
}
