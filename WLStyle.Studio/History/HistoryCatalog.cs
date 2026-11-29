using System.Globalization;
using QuantConnect.WLStyle.Studio.Api;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.ResultImport;
using QuantConnect.WLStyle.Studio.Security;
using Contract = WLStyle.Studio.Contracts;

namespace QuantConnect.WLStyle.Studio.History;

/// <summary>
/// Builds the run list from A2's read-only importer. Nothing is persisted: the list is derived
/// again on every request, so an application restart keeps the same identities and ordering.
/// </summary>
public sealed class HistoryCatalog
{
    public const string DefaultSort = "date-desc";

    private readonly ResultImporter _importer;
    private readonly RootedPathResolver _resolver;
    private readonly StudioRootPaths _roots;

    public HistoryCatalog(ResultImporter importer, RootedPathResolver resolver, StudioRootPaths roots)
    {
        _importer = importer ?? throw new ArgumentNullException(nameof(importer));
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _roots = roots ?? throw new ArgumentNullException(nameof(roots));
    }

    public IReadOnlyList<HistoryRunSummary> List(
        string strategy = null, string from = null, string to = null, string status = null,
        string sort = null, string resultHash = null, string sourceHash = null, string parameter = null)
    {
        var lower = ParseBound(from, isUpper: false);
        var upper = ParseBound(to, isUpper: true);
        var statuses = SplitList(status);
        var strategies = SplitList(strategy);
        var parameterFilter = ParseParameter(parameter);

        var rows = new List<HistoryRunSummary>();
        foreach (var entry in _importer.List())
        {
            // A1's resolver is the single path authority for every enumerated child.
            try
            {
                _resolver.Resolve(StudioRootPaths.NameOfResults, entry.Id);
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
            catch (ArgumentException)
            {
                continue;
            }

            if (!_importer.TryImport(entry.Id, out var document) || document == null)
            {
                rows.Add(new HistoryRunSummary(
                    entry.Id, null, "unavailable", entry.StartedUtc, entry.CompletedUtc,
                    null, null, new Dictionary<string, string>(StringComparer.Ordinal),
                    null, null, ResultImportExceptionReason, "unavailable",
                    "The result document could not be imported; no source file was changed."));
                continue;
            }

            var revision = document.Strategy.SourceRevision;
            var row = new HistoryRunSummary(
                entry.Id,
                document.Strategy.Name,
                document.Run.Status,
                document.Run.StartedUtc,
                document.Run.CompletedUtc,
                document.Configuration.StartDate,
                document.Configuration.EndDate,
                document.Strategy.Parameters,
                HistoryArtifactHash.Compute(_roots, entry.Id, document),
                revision?.Value,
                string.IsNullOrEmpty(revision?.Reason) ? ResultImportExceptionReason : revision.Reason,
                document.ScoreCard.Availability,
                document.ScoreCard.Reason);

            if (!Matches(row, strategies, lower, upper, statuses, resultHash, sourceHash, parameterFilter))
            {
                continue;
            }
            rows.Add(row);
        }

        return ApplySort(rows, sort).ToArray();
    }

    public Contract.StudioResultDocument Load(string id)
    {
        if (!ResultsEndpoints.IsSafeId(id))
        {
            throw new UnauthorizedAccessException("A run id must be a single result folder name.");
        }
        _resolver.Resolve(StudioRootPaths.NameOfResults, id);
        return _importer.Import(id);
    }

    private const string ResultImportExceptionReason = "not recorded by source";

    private static bool Matches(
        HistoryRunSummary row, IReadOnlyList<string> strategies, DateTimeOffset? lower, DateTimeOffset? upper,
        IReadOnlyList<string> statuses, string resultHash, string sourceHash,
        KeyValuePair<string, string>? parameter)
    {
        if (strategies.Count > 0
            && (row.Strategy == null
                || !strategies.Any(value =>
                    row.Strategy.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0)))
        {
            return false;
        }
        if (statuses.Count > 0 && !statuses.Any(value =>
                string.Equals(value, row.Status, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(resultHash)
            && (row.ResultHash == null
                || !row.ResultHash.StartsWith(resultHash.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(sourceHash)
            && (row.SourceHash == null
                || !row.SourceHash.StartsWith(sourceHash.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }
        if (parameter.HasValue)
        {
            var wanted = parameter.Value;
            if (!row.Parameters.TryGetValue(wanted.Key, out var actual)
                || !string.Equals(actual, wanted.Value, StringComparison.Ordinal))
            {
                return false;
            }
        }

        if (lower.HasValue || upper.HasValue)
        {
            var start = row.StartedUtc ?? row.IntervalStartUtc ?? row.CompletedUtc;
            var end = row.CompletedUtc ?? row.IntervalEndUtc ?? row.StartedUtc;
            if (lower.HasValue && end.HasValue && end.Value < lower.Value)
            {
                return false;
            }
            if (upper.HasValue && start.HasValue && start.Value > upper.Value)
            {
                return false;
            }
        }
        return true;
    }

    private static DateTimeOffset? ParseBound(string value, bool isUpper)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            throw new ArgumentException("Date filters must be ISO dates or timestamps.");
        }
        // A bare calendar day means the whole day, inclusive at both ends.
        if (value.Trim().Length <= 10 && parsed.TimeOfDay == TimeSpan.Zero)
        {
            return isUpper ? parsed.AddDays(1) : parsed;
        }
        return parsed;
    }

    private static IReadOnlyList<string> SplitList(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return Array.Empty<string>();
        }
        return value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static KeyValuePair<string, string>? ParseParameter(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        var separator = value.IndexOf('=');
        if (separator <= 0 || separator == value.Length - 1)
        {
            throw new ArgumentException("The parameter filter must be 'name=value'.");
        }
        return new KeyValuePair<string, string>(
            value[..separator].Trim(), value[(separator + 1)..].Trim());
    }

    /// <summary>
    /// Total ordering: every key chain ends in the id, so equal timestamps or equal strategy names
    /// can never depend on enumeration order or filesystem order.
    /// </summary>
    internal static IReadOnlyList<HistoryRunSummary> ApplySort(
        IEnumerable<HistoryRunSummary> rows, string sort)
    {
        var key = string.IsNullOrWhiteSpace(sort) ? DefaultSort : sort.Trim().ToLowerInvariant();
        return key switch
        {
            "id" or "id-asc" => rows.OrderBy(row => row.Id, StringComparer.Ordinal).ToArray(),
            "id-desc" => rows.OrderByDescending(row => row.Id, StringComparer.Ordinal).ToArray(),
            "strategy" or "strategy-asc" => rows
                .OrderBy(row => row.Strategy ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ThenBy(row => row.Id, StringComparer.Ordinal).ToArray(),
            "strategy-desc" => rows
                .OrderByDescending(row => row.Strategy ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ThenBy(row => row.Id, StringComparer.Ordinal).ToArray(),
            "status" or "status-asc" => rows
                .OrderBy(row => row.Status ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ThenBy(row => row.Id, StringComparer.Ordinal).ToArray(),
            "status-desc" => rows
                .OrderByDescending(row => row.Status ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ThenBy(row => row.Id, StringComparer.Ordinal).ToArray(),
            "date-asc" => rows
                .OrderBy(row => (row.StartedUtc ?? row.CompletedUtc) ?? DateTimeOffset.MinValue)
                .ThenBy(row => (row.CompletedUtc ?? row.StartedUtc) ?? DateTimeOffset.MinValue)
                .ThenBy(row => row.Id, StringComparer.Ordinal).ToArray(),
            "date-desc" => rows
                .OrderByDescending(row => (row.StartedUtc ?? row.CompletedUtc) ?? DateTimeOffset.MinValue)
                .ThenByDescending(row => (row.CompletedUtc ?? row.StartedUtc) ?? DateTimeOffset.MinValue)
                .ThenBy(row => row.Id, StringComparer.Ordinal).ToArray(),
            _ => throw new ArgumentException("Unsupported history sort key.")
        };
    }
}
