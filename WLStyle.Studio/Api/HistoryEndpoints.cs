using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.History;
using QuantConnect.WLStyle.Studio.ResultImport;
using QuantConnect.WLStyle.Studio.Security;
using Contract = WLStyle.Studio.Contracts;

namespace QuantConnect.WLStyle.Studio.Api;

/// <summary>
/// Read-only history list/compare plus a deliberately two-step delete. All mutating requests pass
/// through A1's origin/CSRF gate; all destructive paths pass through no-follow verification.
/// </summary>
public static class HistoryEndpoints
{
    private static readonly Type[] ExpectedFailures =
    {
        typeof(ResultImportException), typeof(UnauthorizedAccessException), typeof(ArgumentException),
        typeof(IOException), typeof(InvalidOperationException), typeof(JsonException),
        typeof(FormatException), typeof(OverflowException)
    };

    public static IEndpointRouteBuilder MapHistoryEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        endpoints.MapGet("/api/history", (
            HttpContext context, ResultImporter importer, RootedPathResolver resolver,
            StudioRootPaths roots, IConfiguration configuration, ILoggerFactory loggerFactory) =>
        {
            try
            {
                var query = context.Request.Query;
                var filters = new HistoryListFilters(
                    Split(HistoryQuery.Single(query, "strategy")),
                    HistoryQuery.Date("from", HistoryQuery.Single(query, "from"), false),
                    HistoryQuery.Date("to", HistoryQuery.Single(query, "to"), true),
                    Split(HistoryQuery.Single(query, "status")),
                    HistoryQuery.HashPrefix("resultHash", HistoryQuery.Single(query, "resultHash")),
                    HistoryQuery.HashPrefix("sourceHash", HistoryQuery.Single(query, "sourceHash")),
                    HistoryQuery.Parameter(HistoryQuery.Single(query, "parameter")),
                    Sort(HistoryQuery.Single(query, "sort")),
                    HistoryQuery.Offset(HistoryQuery.Single(query, "offset")),
                    HistoryQuery.Limit(HistoryQuery.Single(query, "limit"),
                        HistoryBounds.DefaultLimit, HistoryBounds.MaxLimit));
                HistoryQuery.ValidateInterval(filters.From, filters.To);
                HistoryCatalog.ValidateSort(filters.Sort);
                var page = new HistoryCatalog(importer, resolver, roots, configuration).List(filters);
                context.Response.Headers["X-Total-Count"] =
                    page.TotalCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
                context.Response.Headers["X-Offset"] =
                    page.Offset.ToString(System.Globalization.CultureInfo.InvariantCulture);
                context.Response.Headers["X-Limit"] =
                    page.Limit.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return Results.Json(page.Runs, json);
            }
            catch (HistoryQueryException exception)
            {
                return FilterError(exception);
            }
            catch (Exception exception) when (IsExpected(exception))
            {
                loggerFactory.CreateLogger(nameof(HistoryEndpoints)).LogError(exception, "History list failed");
                return Error(StatusCodes.Status400BadRequest, "Unable to list history.", "import failed");
            }
        });

        endpoints.MapGet("/api/history/compare", (
            HttpContext context, ResultImporter importer, RootedPathResolver resolver,
            StudioRootPaths roots, IConfiguration configuration, ILoggerFactory loggerFactory) =>
        {
            try
            {
                var query = context.Request.Query;
                var a = HistoryQuery.Single(query, "a", required: true);
                var b = HistoryQuery.Single(query, "b", required: true);
                foreach (var id in new[] { a, b })
                {
                    if (!ResultsEndpoints.IsSafeId(id))
                    {
                        return Error(StatusCodes.Status400BadRequest, "invalid query", "unsafe run id",
                            id: id);
                    }
                }
                var offset = HistoryQuery.Offset(HistoryQuery.Single(query, "offset"));
                var limit = HistoryQuery.Limit(HistoryQuery.Single(query, "limit"),
                    HistoryBounds.DefaultComparePoints, HistoryBounds.MaxComparePoints);
                var from = HistoryQuery.Date("from", HistoryQuery.Single(query, "from"), false);
                var to = HistoryQuery.Date("to", HistoryQuery.Single(query, "to"), true);
                HistoryQuery.ValidateInterval(from, to);

                var catalog = new HistoryCatalog(importer, resolver, roots, configuration);
                if (!TryLoad(catalog, a, loggerFactory, out var left, out var error))
                {
                    return error;
                }
                if (!TryLoad(catalog, b, loggerFactory, out var right, out error))
                {
                    return error;
                }
                return Results.Json(new HistoryComparer().Compare(left, right, offset, limit, from, to), json);
            }
            catch (HistoryQueryException exception)
            {
                return FilterError(exception);
            }
            catch (Exception exception) when (IsExpected(exception))
            {
                loggerFactory.CreateLogger(nameof(HistoryEndpoints))
                    .LogError(exception, "History comparison failed");
                return Error(StatusCodes.Status400BadRequest, "Unable to compare runs.", "import failed");
            }
        });

        endpoints.MapPost("/api/history/{id}/delete-token", (
            string id, HttpContext context, ResultImporter importer, StudioRootPaths roots,
            ILoggerFactory loggerFactory) =>
        {
            var logger = loggerFactory.CreateLogger(nameof(HistoryEndpoints));
            return Guarded(id, logger, "Delete confirmation failed", () =>
            {
                var session = context.Request.Cookies[StudioSecurityMiddleware.SessionCookie] ?? string.Empty;
                var issued = new RunFolderDeleter(importer, roots, logger).IssueToken(id, session);
                context.Response.Headers["Cache-Control"] = "no-store";
                return Results.Json(issued, json);
            });
        });

        endpoints.MapDelete("/api/history/{id}", (
            string id, HttpContext context, ResultImporter importer, StudioRootPaths roots,
            ILoggerFactory loggerFactory) =>
        {
            var logger = loggerFactory.CreateLogger(nameof(HistoryEndpoints));
            if (context.Request.Query.ContainsKey("token"))
            {
                return Error(StatusCodes.Status400BadRequest, "invalid confirmation token",
                    "token must be in the X-Confirm-Token header", id: id);
            }
            var headers = context.Request.Headers["X-Confirm-Token"];
            if (headers.Count == 0 || string.IsNullOrWhiteSpace(headers.ToString()))
            {
                return Error(StatusCodes.Status400BadRequest, "confirmation token required",
                    "header required", id: id);
            }
            if (headers.Count != 1)
            {
                return Error(StatusCodes.Status400BadRequest, "invalid confirmation token",
                    "exactly one X-Confirm-Token header is allowed", id: id);
            }
            var token = headers[0];
            var session = context.Request.Cookies[StudioSecurityMiddleware.SessionCookie] ?? string.Empty;
            return Guarded(id, logger, "History delete failed",
                () => Results.Json(new RunFolderDeleter(importer, roots, logger).Delete(id, token, session), json));
        });

        return endpoints;
    }

    /// <summary>Maps every delete refusal to the one JSON error shape with a fixed code.</summary>
    private static IResult Guarded(string id, ILogger logger, string failure, Func<IResult> action)
    {
        try
        {
            return action();
        }
        catch (DeleteRefusedException refusal)
        {
            return Error(refusal.Status, refusal.Code, refusal.Reason, id: id);
        }
        catch (UnauthorizedAccessException)
        {
            return Rejected(id);
        }
        catch (ResultNotFoundException)
        {
            return NotFound(id);
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            logger.LogError(exception, failure);
            return Error(StatusCodes.Status400BadRequest, "Unable to delete run.", "delete failed", id: id);
        }
    }

    private static bool TryLoad(HistoryCatalog catalog, string id, ILoggerFactory logs,
        out Contract.StudioResultDocument document, out IResult error)
    {
        try
        {
            document = catalog.Load(id);
            error = null;
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            document = null;
            error = Error(StatusCodes.Status400BadRequest, "Path rejected.", "Path rejected.", id: id);
            return false;
        }
        catch (ResultNotFoundException)
        {
            document = null;
            error = Error(StatusCodes.Status404NotFound, "not found", "run not found", id: id);
            return false;
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            logs.CreateLogger(nameof(HistoryEndpoints)).LogError(exception, "Result import failed for {RunId}", id);
            document = null;
            error = Error(StatusCodes.Status400BadRequest, "Unable to import result.", "import failed", id: id);
            return false;
        }
    }

    private static IReadOnlyList<string> Split(string value) =>
        string.IsNullOrWhiteSpace(value)
            ? Array.Empty<string>()
            : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Sort(string value) => value?.Trim().ToLowerInvariant();

    private static bool IsExpected(Exception exception) =>
        ExpectedFailures.Any(type => type.IsInstanceOfType(exception));

    private static IResult FilterError(HistoryQueryException exception) =>
        Error(StatusCodes.Status400BadRequest, "invalid filter", exception.Message, exception.Field);

    /// <summary>One JSON error shape everywhere. Only short, path-free ids are reflected.</summary>
    private static IResult Error(int statusCode, string error, string reason,
        string field = null, string id = null)
    {
        var body = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["error"] = error,
            ["reason"] = reason
        };
        if (field != null)
        {
            body["field"] = field;
        }
        if (ResultsEndpoints.IsSafeId(id))
        {
            body["id"] = id;
        }
        return Results.Json(body, statusCode: statusCode);
    }

    private static IResult Rejected(string id) => Error(
        StatusCodes.Status400BadRequest, "Path rejected.", "Path rejected.", id: id);

    private static IResult NotFound(string id) => Error(
        StatusCodes.Status404NotFound, "not found", "run not found", id: id);
}
