using System.Text.Json;
using Microsoft.Extensions.Logging;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.History;
using QuantConnect.WLStyle.Studio.ResultImport;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.Api;

/// <summary>
/// Read-only history list/compare plus a deliberately two-step delete. All mutating requests pass
/// through A1's origin/CSRF gate; all paths pass through A1's RootedPathResolver.
/// </summary>
public static class HistoryEndpoints
{
    public static IEndpointRouteBuilder MapHistoryEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        endpoints.MapGet("/api/history", (
            HttpContext context, ResultImporter importer, RootedPathResolver resolver,
            StudioRootPaths roots) =>
        {
            var catalog = new HistoryCatalog(importer, resolver, roots);
            try
            {
                return Results.Json(catalog.List(
                    (string)context.Request.Query["strategy"],
                    (string)context.Request.Query["from"],
                    (string)context.Request.Query["to"],
                    (string)context.Request.Query["status"],
                    (string)context.Request.Query["sort"],
                    (string)context.Request.Query["resultHash"],
                    (string)context.Request.Query["sourceHash"],
                    (string)context.Request.Query["parameter"]), json);
            }
            catch (ArgumentException)
            {
                return Results.BadRequest(new { error = "Invalid history filter." });
            }
            catch (UnauthorizedAccessException)
            {
                return Results.BadRequest(new { error = "Path rejected." });
            }
            catch (Exception exception) when (IsExpectedImportFailure(exception))
            {
                return Results.BadRequest(new { error = "Unable to list history.", reason = "import failed" });
            }
        });

        endpoints.MapGet("/api/history/compare", (
            string a, string b, ResultImporter importer, RootedPathResolver resolver,
            StudioRootPaths roots, ILoggerFactory loggerFactory) =>
        {
            if (!ResultsEndpoints.IsSafeId(a) || !ResultsEndpoints.IsSafeId(b))
            {
                return Results.BadRequest(new { error = "Two valid run ids are required." });
            }
            var catalog = new HistoryCatalog(importer, resolver, roots);
            try
            {
                var left = catalog.Load(a);
                var right = catalog.Load(b);
                return Results.Json(new HistoryComparer().Compare(left, right), json);
            }
            catch (UnauthorizedAccessException)
            {
                return Rejected(a);
            }
            catch (ResultNotFoundException)
            {
                return NotFound(a);
            }
            catch (Exception exception) when (IsExpectedImportFailure(exception))
            {
                loggerFactory.CreateLogger(nameof(HistoryEndpoints))
                    .LogError(exception, "History comparison import failed");
                return Results.BadRequest(new
                {
                    error = "Unable to import result.", reason = "import failed", id = a
                });
            }
        });

        endpoints.MapPost("/api/history/{id}/delete-token", (
            string id, ResultImporter importer, RootedPathResolver resolver, StudioRootPaths roots,
            ILoggerFactory loggerFactory) =>
        {
            var deleter = new RunFolderDeleter(resolver, roots);
            try
            {
                var directory = deleter.ResolveRun(id, out _);
                deleter.EnsureNoLinks(directory);
                var fingerprint = Fingerprint(importer, roots, id);
                var store = DeleteConfirmationStore.ForRoot(RootedPathResolver.Canonicalize(roots.Results));
                return Results.Json(store.Issue(id, directory, fingerprint), json);
            }
            catch (UnauthorizedAccessException)
            {
                return Rejected(id);
            }
            catch (ResultNotFoundException)
            {
                return NotFound(id);
            }
            catch (Exception exception) when (IsExpectedImportFailure(exception))
            {
                loggerFactory.CreateLogger(nameof(HistoryEndpoints))
                    .LogError(exception, "Delete confirmation import failed");
                return Results.BadRequest(new
                {
                    error = "Unable to import result.", reason = "import failed", id
                });
            }
        });

        endpoints.MapDelete("/api/history/{id}", (
            string id, HttpContext context, ResultImporter importer, RootedPathResolver resolver,
            StudioRootPaths roots, ILoggerFactory loggerFactory) =>
        {
            var token = context.Request.Headers["X-Confirm-Token"].ToString();
            if (string.IsNullOrWhiteSpace(token))
            {
                token = context.Request.Query["token"].ToString();
            }
            if (string.IsNullOrWhiteSpace(token))
            {
                return WithId(new { error = "confirmation token required" }, id,
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var deleter = new RunFolderDeleter(resolver, roots);
            try
            {
                var directory = deleter.ResolveRun(id, out _);
                var fingerprint = Fingerprint(importer, roots, id);
                var store = DeleteConfirmationStore.ForRoot(RootedPathResolver.Canonicalize(roots.Results));
                var verdict = store.Validate(token, id, directory, fingerprint);
                if (verdict != null)
                {
                    return WithId(new { error = "invalid confirmation token", reason = verdict },
                        id, statusCode: StatusCodes.Status403Forbidden);
                }

                // Checked again immediately before the first unlink: nothing outside the root is
                // ever traversed, and a link planted after the POST is refused rather than followed.
                deleter.EnsureNoLinks(directory);
                deleter.Delete(directory);
                return Results.Json(new DeleteResult(id, true), json);
            }
            catch (UnauthorizedAccessException)
            {
                return Rejected(id);
            }
            catch (ResultNotFoundException)
            {
                return NotFound(id);
            }
            catch (Exception exception) when (IsExpectedImportFailure(exception))
            {
                loggerFactory.CreateLogger(nameof(HistoryEndpoints))
                    .LogError(exception, "History delete failed");
                return Results.BadRequest(new { error = "Unable to delete run.", reason = "import failed" });
            }
        });

        return endpoints;
    }

    private static string Fingerprint(ResultImporter importer, StudioRootPaths roots, string id)
    {
        var document = importer.Import(id);
        return HistoryArtifactHash.Compute(roots, id, document)
               ?? throw new ResultImportException("The result artifact has no stable identity.");
    }

    // A single shared predicate keeps the catch filters readable and never inspects exception text.
    private static bool IsExpectedImportFailure(Exception exception) =>
        exception is ResultImportException or UnauthorizedAccessException or ArgumentException
            or IOException or InvalidOperationException or JsonException;

    private static IResult Rejected(string id) => WithId(
        new { error = "Path rejected.", reason = "Path rejected." }, id,
        statusCode: StatusCodes.Status400BadRequest);

    private static IResult NotFound(string id) => WithId(
        new { error = "not found" }, id, statusCode: StatusCodes.Status404NotFound);

    /// <summary>Only short, path-free ids are echoed; framework text and paths never reach the wire.</summary>
    private static IResult WithId<T>(T payload, string id, int statusCode)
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
        return Results.Json(body, statusCode: statusCode);
    }
}
