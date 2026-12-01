using System.Globalization;
using System.Text.RegularExpressions;

namespace QuantConnect.WLStyle.Studio.History;

/// <summary>A rejected query field. Never carries request text into the wire body.</summary>
public sealed class HistoryQueryException : ArgumentException
{
    public HistoryQueryException(string field, string reason) : base(reason)
    {
        Field = field;
    }

    public string Field { get; }
}

public static class HistoryBounds
{
    public const int DefaultLimit = 100;
    public const int MaxLimit = 200;
    public const int MaxScannedRuns = 2000;
    public const int DefaultComparePoints = 1000;
    public const int MaxComparePoints = 5000;
    /// <summary>
    /// Hard cap on equity points retained for the compare join (below the importer's default
    /// 1,000,000-row ceiling). Narrow <c>from</c>/<c>to</c> before this budget is reached.
    /// </summary>
    public const int MaxCompareIndexedPoints = 100_000;
    public const int MaxWarnings = 50;
    public const int MaxMetricRows = 500;
    public const int MaxTradeKeys = 5000;
    public const int MaxQueryLength = 256;
    public const int MaxGapSegments = 100;
    public const int MaxListParameters = 64;
    public const int MaxTextLength = 256;
}

/// <summary>
/// One end of a UTC date filter. A bare day <c>from</c> is its midnight (inclusive); a bare day
/// <c>to</c> is the next midnight, exclusive, so the whole day is included. An explicit timestamp
/// is an exact instant and is inclusive at either end.
/// </summary>
public readonly record struct DateBound(DateTimeOffset Instant, bool Inclusive)
{
    public bool AdmitsAtOrAfter(DateTimeOffset value) => value >= Instant;

    public bool AdmitsAtOrBefore(DateTimeOffset value) => Inclusive ? value <= Instant : value < Instant;
}

/// <summary>Strict, pre-I/O query parsing. Every rejected value names its field.</summary>
public static class HistoryQuery
{
    private static readonly string[] DateFormats =
    {
        "yyyy-MM-dd", "yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
        "yyyy-MM-dd'T'HH:mm:sszzz", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"
    };
    private static readonly Regex HashPattern = new("^[0-9a-fA-F]{4,64}$", RegexOptions.Compiled);
    private static readonly Regex ParameterNamePattern =
        new("^[A-Za-z0-9_.-]{1,128}$", RegexOptions.Compiled);

    /// <summary>Absent is null. A repeated key, an empty value or an oversized value is a field error.</summary>
    public static string Single(IQueryCollection query, string field, bool required = false)
    {
        if (!query.TryGetValue(field, out var values))
        {
            if (required)
            {
                throw new HistoryQueryException(field, "required");
            }
            return null;
        }
        if (values.Count != 1)
        {
            throw new HistoryQueryException(field, "must appear once");
        }
        var value = values[0];
        if (value == null || value.Length > HistoryBounds.MaxQueryLength)
        {
            throw new HistoryQueryException(field, "too long");
        }
        if (value.Trim().Length == 0)
        {
            throw new HistoryQueryException(field, "must not be empty; omit the field instead");
        }
        return value;
    }

    public static DateBound? Date(string field, string value, bool upper)
    {
        if (value == null)
        {
            return null;
        }
        if (!DateTimeOffset.TryParseExact(value, DateFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            throw new HistoryQueryException(field, "expected an ISO date or timestamp");
        }
        if (value.Length != 10)
        {
            return new DateBound(parsed, true);
        }
        if (!upper)
        {
            return new DateBound(parsed, true);
        }
        if (parsed.UtcDateTime.Date >= DateTime.MaxValue.Date)
        {
            throw new HistoryQueryException(field, "date is out of range");
        }
        return new DateBound(parsed.AddDays(1), false);
    }

    /// <summary>Equal exact bounds are a valid one-instant interval; an empty or inverted one is not.</summary>
    public static void ValidateInterval(DateBound? from, DateBound? to)
    {
        if (!from.HasValue || !to.HasValue)
        {
            return;
        }
        var empty = to.Value.Inclusive
            ? from.Value.Instant > to.Value.Instant
            : from.Value.Instant >= to.Value.Instant;
        if (empty)
        {
            throw new HistoryQueryException("to", "must not be before from");
        }
    }

    public static int Offset(string value)
    {
        if (value == null)
        {
            return 0;
        }
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var offset))
        {
            throw new HistoryQueryException("offset", "must be a non-negative integer");
        }
        return offset;
    }

    public static int Limit(string value, int defaultLimit, int maxLimit)
    {
        if (value == null)
        {
            return defaultLimit;
        }
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var limit)
            || limit < 1 || limit > maxLimit)
        {
            throw new HistoryQueryException("limit", $"must be between 1 and {maxLimit}");
        }
        return limit;
    }

    public static string HashPrefix(string field, string value)
    {
        if (value == null)
        {
            return null;
        }
        if (!HashPattern.IsMatch(value))
        {
            throw new HistoryQueryException(field, "expected 4-64 hex digits");
        }
        return value.ToLowerInvariant();
    }

    public static KeyValuePair<string, string>? Parameter(string value)
    {
        if (value == null)
        {
            return null;
        }
        var separator = value.IndexOf('=');
        if (separator < 1 || separator == value.Length - 1)
        {
            throw new HistoryQueryException("parameter", "expected name=value");
        }
        var name = value[..separator];
        var raw = value[(separator + 1)..];
        if (!ParameterNamePattern.IsMatch(name) || raw.Length > 256)
        {
            throw new HistoryQueryException("parameter", "invalid name or value");
        }
        return new KeyValuePair<string, string>(name, raw);
    }
}
