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
            StudioRootPaths roots, IConfiguration configuration) =>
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
                if (filters.From.HasValue && filters.To.HasValue && filters.From.Value >= filters.To.Value)
                {
                    throw new HistoryQueryException("filter", "inverted date interval");
                }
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
                var from = HistoryQuery.Date("from", HistoryQuery.Single(query, "from"), false)?.UtcDateTime;
                var to = HistoryQuery.Date("to", HistoryQuery.Single(query, "to"), true)?.UtcDateTime;
                if (from.HasValue && to.HasValue && from.Value >= to.Value)
                {
                    throw new HistoryQueryException("filter", "inverted date interval");
                }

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
            string id, HttpContext context, ResultImporter importer, RootedPathResolver resolver,
            StudioRootPaths roots, IConfiguration configuration, ILoggerFactory loggerFactory) =>
        {
            var deleter = new RunFolderDeleter();
            SemaphoreSlim gate = null;
            string run = null;
            try
            {
                run = deleter.Validate(resolver, roots, id);
                var busy = deleter.CheckActive(run);
                if (busy != null)
                {
                    return Error(StatusCodes.Status409Conflict, "run-active", busy, id: id);
                }
                gate = deleter.Acquire(run);
                var root = HistoryPathGuard.CanonicalRoot(roots);
                var fingerprint = RunFingerprint.Capture(run, root, configuration);
                var store = DeleteConfirmationStore.ForRoot(root);
                context.Response.Headers["Cache-Control"] = "no-store";
                return Results.Json(store.Issue(id, run, fingerprint), json);
            }
            catch (RunActiveException exception)
            {
                return Error(StatusCodes.Status409Conflict, "run-active", exception.Reason, id: id);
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
                loggerFactory.CreateLogger(nameof(HistoryEndpoints))
                    .LogError(exception, "Delete confirmation failed");
                return Error(StatusCodes.Status400BadRequest, "Unable to import result.", "import failed", id: id);
            }
            finally
            {
                if (gate != null && run != null)
                {
                    RunFolderDeleter.Release(run, gate);
                }
            }
        });

        endpoints.MapDelete("/api/history/{id}", (
            string id, HttpContext context, ResultImporter importer, RootedPathResolver resolver,
            StudioRootPaths roots, IConfiguration configuration, ILoggerFactory loggerFactory) =>
        {
            var logger = loggerFactory.CreateLogger(nameof(HistoryEndpoints));
            var token = context.Request.Headers["X-Confirm-Token"].ToString();
            if (context.Request.Query.ContainsKey("token"))
            {
                return Error(StatusCodes.Status400BadRequest, "invalid confirmation token",
                    "token must be in the X-Confirm-Token header", id: id);
            }
            if (string.IsNullOrWhiteSpace(token))
            {
                return Error(StatusCodes.Status400BadRequest, "confirmation token required",
                    "header required", id: id);
            }

            var deleter = new RunFolderDeleter();
            SemaphoreSlim gate = null;
            string run = null;
            try
            {
                run = deleter.Validate(resolver, roots, id);
                var root = HistoryPathGuard.CanonicalRoot(roots);
                var store = DeleteConfirmationStore.ForRoot(root);
                var verdict = store.Check(token, id, run, RunFingerprint.Capture(run, root, configuration));
                if (verdict == "changed")
                {
                    return Error(StatusCodes.Status409Conflict, "run-changed", "run inventory changed", id: id);
                }
                if (verdict != null)
                {
                    return Error(StatusCodes.Status403Forbidden, "invalid confirmation token", verdict, id: id);
                }

                var busy = deleter.CheckActive(run);
                if (busy != null)
                {
                    return Error(StatusCodes.Status409Conflict, "run-active", busy, id: id);
                }
                gate = deleter.Acquire(run);
                // Re-pin and re-check identity under the lock, then rename exactly once.
                var trash = HistoryPathGuard.PrepareTrash(roots);
                HistoryPathGuard.ValidateRunIdentity(run, trash);
                var finalVerdict = store.Check(token, id, run, RunFingerprint.Capture(run, root, configuration));
                if (finalVerdict != null)
                {
                    return finalVerdict == "changed"
                        ? Error(StatusCodes.Status409Conflict, "run-changed", "run inventory changed", id: id)
                        : Error(StatusCodes.Status403Forbidden, "invalid confirmation token", finalVerdict, id: id);
                }
                if (!store.Consume(token))
                {
                    return Error(StatusCodes.Status403Forbidden, "invalid confirmation token", "already used", id: id);
                }
                var retired = deleter.RenameToTrash(run, trash, id);
                store.InvalidateRun(id, run);
                try
                {
                    deleter.Purge(retired, trash, logger);
                }
                catch (Exception purgeException) when (IsExpected(purgeException))
                {
                    logger.LogWarning(purgeException, "Trash purge deferred");
                }
                return Results.Json(new DeleteResult(id, true), json);
            }
            catch (RunActiveException exception)
            {
                return Error(StatusCodes.Status409Conflict, "run-active", exception.Reason, id: id);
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
                logger.LogError(exception, "History delete failed");
                return Error(StatusCodes.Status400BadRequest, "Unable to delete run.", "import failed", id: id);
            }
            finally
            {
                if (gate != null && run != null)
                {
                    RunFolderDeleter.Release(run, gate);
                }
            }
        });

        return endpoints;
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
