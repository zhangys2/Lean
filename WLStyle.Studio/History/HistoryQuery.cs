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
    public const int MaxWarnings = 50;
    public const int MaxMetricRows = 500;
    public const int MaxTradeKeys = 5000;
    public const int MaxFingerprintEntries = 4096;
    public const int MaxFingerprintDepth = 16;
    public const int MaxTrashEntries = 512;
    public const int MaxQueryLength = 256;
}

/// <summary>Strict, pre-I/O query parsing. All date bounds are inclusive at from, and date-only
/// to is an exclusive next-midnight boundary.</summary>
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
        return value.Length == 0 ? null : value;
    }

    public static DateTimeOffset? Date(string field, string value, bool upper)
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
        // A bare day means [midnight, next midnight); a timestamp is an exact instant.
        if (value.Length == 10)
        {
            return upper ? parsed.AddDays(1) : parsed;
        }
        return parsed;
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
