using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using QuantConnect.WLStyle.Studio.ResultImport;
using Contract = WLStyle.Studio.Contracts;

namespace QuantConnect.WLStyle.Studio.Api;

/// <summary>Read-only results API. All imports are resolved through the configured results root.</summary>
public static class ResultsEndpoints
{
    public const int DefaultLimit = 100;
    public const int MaxLimit = 200;
    public const int MaxReflectedIdLength = 128;

    /// <summary>
    /// v1 types an absent decimal as <c>SourceValue&lt;decimal&gt;</c>, whose value is 0 rather
    /// than null. Until the contract is amended, never publish that fabricated zero.
    /// </summary>
    private sealed class DecimalSourceValueConverter : JsonConverter<Contract.SourceValue<decimal>>
    {
        public override Contract.SourceValue<decimal> Read(
            ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException("Result documents are read-only.");

        public override void Write(
            Utf8JsonWriter writer, Contract.SourceValue<decimal> value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WritePropertyName("value");
            if (value == null || (value.Reason != null && value.Value == 0m))
            {
                writer.WriteNullValue();
            }
            else
            {
                JsonSerializer.Serialize(writer, value.Value, options);
            }
            writer.WritePropertyName("reason");
            JsonSerializer.Serialize(writer, value?.Reason, options);
            writer.WriteEndObject();
        }
    }

    public static IEndpointRouteBuilder MapResultsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        json.Converters.Add(new DecimalSourceValueConverter());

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

        endpoints.MapGet("/api/results/{id}", (string id, ResultImporter importer) =>
        {
            try
            {
                return Results.Json(importer.Import(id), json);
            }
            catch (UnauthorizedAccessException)
            {
                return RejectedPath(id);
            }
            catch (ResultNotFoundException exception)
            {
                return NotFound(id, exception);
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
                return BadImport(id, exception);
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

    private static IResult RejectedPath(string id) => Results.BadRequest(WithId(new
    {
        error = "Path rejected.",
        reason = "Path rejected."
    }, id));

    private static IResult NotFound(string id, ResultNotFoundException exception) =>
        Results.Json(WithId(new { error = "not found" }, id, exception.Message),
            statusCode: StatusCodes.Status404NotFound);

    private static IResult LimitRejected(string id, ResultLimitException exception) =>
        Results.Json(WithId(new { error = "unavailable", reason = exception.Message }, id),
            statusCode: StatusCodes.Status404NotFound);

    private static IResult BadImport(string id, Exception exception) =>
        Results.BadRequest(WithId(new { error = "Unable to import result.", reason = exception.Message }, id));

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
            error = RejectedPath(id);
            return false;
        }
        catch (ResultNotFoundException exception)
        {
            document = null;
            error = NotFound(id, exception);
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
            error = BadImport(id, exception);
            return false;
        }
    }
}
