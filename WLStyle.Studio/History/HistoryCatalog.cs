using System.Globalization;
using QuantConnect.WLStyle.Studio.Api;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.ResultImport;
using QuantConnect.WLStyle.Studio.Security;
using Contract = WLStyle.Studio.Contracts;

namespace QuantConnect.WLStyle.Studio.History;

/// <summary>Normalized filter values. All validation happens before any disk I/O.</summary>
public sealed record HistoryListFilters(
    IReadOnlyList<string> Strategies,
    DateTimeOffset? From,
    DateTimeOffset? To,
    IReadOnlyList<string> Statuses,
    string ResultHash,
    string SourceHash,
    KeyValuePair<string, string>? Parameter,
    string Sort,
    int Offset,
    int Limit)
{
    public bool HasDateFilter => From.HasValue || To.HasValue;
    public bool HasAnyFilter => Strategies.Count > 0 || Statuses.Count > 0 || HasDateFilter
                               || ResultHash != null || SourceHash != null || Parameter.HasValue;
}

public sealed record HistoryListPage(
    IReadOnlyList<HistoryRunSummary> Runs, int TotalCount, int Offset, int Limit);

/// <summary>
/// Builds the run list from A2's read-only importer. Nothing is persisted: the list is derived
/// again on every request, so an application restart keeps the same identities and ordering.
/// The scan is bounded and expensive hashes are computed only for the returned page.
/// </summary>
public sealed class HistoryCatalog
{
    public const string DefaultSort = "date-desc";
    private static readonly HashSet<string> SortKeys = new(StringComparer.Ordinal)
    {
        "date-desc", "date-asc", "strategy-asc", "strategy-desc", "status-asc", "status-desc",
        "id-asc", "id-desc"
    };

    private readonly ResultImporter _importer;
    private readonly RootedPathResolver _resolver;
    private readonly StudioRootPaths _roots;
    private readonly long _hashLimit;

    public HistoryCatalog(ResultImporter importer, RootedPathResolver resolver,
        StudioRootPaths roots, Microsoft.Extensions.Configuration.IConfiguration configuration = null)
    {
        _importer = importer ?? throw new ArgumentNullException(nameof(importer));
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _roots = roots ?? throw new ArgumentNullException(nameof(roots));
        _hashLimit = configuration == null
            ? ResultImportOptions.DefaultMaxResultJsonBytes
            : ResultImportOptions.From(configuration).MaxResultJsonBytes;
    }

    public static void ValidateSort(string sort)
    {
        if (sort != null && !SortKeys.Contains(sort))
        {
            throw new HistoryQueryException("sort", "unsupported sort key");
        }
    }

    public HistoryListPage List(HistoryListFilters filters)
    {
        var rows = new List<HistoryRunSummary>();
        var scanned = 0;
        foreach (var entry in _importer.List())
        {
            if (++scanned > HistoryBounds.MaxScannedRuns)
            {
                throw new HistoryQueryException("filter", "too many runs; narrow the filters");
            }
            try
            {
                _resolver.Resolve(StudioRootPaths.NameOfResults, entry.Id);
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or ArgumentException)
            {
                continue;
            }

            if (!_importer.TryImport(entry.Id, out var document) || document == null)
            {
                var unavailable = new HistoryRunSummary(
                    entry.Id, null, "unavailable", entry.StartedUtc, entry.CompletedUtc,
                    null, null, new Dictionary<string, string>(StringComparer.Ordinal),
                    null, null, ResultImporter.NotRecorded, "unavailable",
                    "The result document could not be imported; no source file was changed.");
                if (Matches(unavailable, filters))
                {
                    rows.Add(unavailable);
                }
                continue;
            }

            var revision = document.Strategy.SourceRevision;
            var row = new HistoryRunSummary(
                entry.Id, document.Strategy.Name, document.Run.Status,
                document.Run.StartedUtc, document.Run.CompletedUtc,
                document.Configuration.StartDate, document.Configuration.EndDate,
                document.Strategy.Parameters,
                filters.ResultHash == null
                    ? null
                    : HistoryArtifactHash.Compute(_roots, entry.Id, document, _hashLimit),
                revision?.Value,
                string.IsNullOrEmpty(revision?.Reason) ? ResultImporter.NotRecorded : revision.Reason,
                document.ScoreCard.Availability, document.ScoreCard.Reason);
            if (Matches(row, filters))
            {
                rows.Add(row);
            }
        }

        var sorted = ApplySort(rows, filters.Sort ?? DefaultSort);
        var page = sorted.Skip(filters.Offset).Take(filters.Limit);
        var materialized = new List<HistoryRunSummary>();
        foreach (var row in page)
        {
            if (row.ResultHash != null)
            {
                materialized.Add(row);
                continue;
            }
            string hash = null;
            if (_importer.TryImport(row.Id, out var document) && document != null)
            {
                hash = HistoryArtifactHash.Compute(_roots, row.Id, document, _hashLimit);
            }
            materialized.Add(row with { ResultHash = hash });
        }
        return new HistoryListPage(materialized, sorted.Count, filters.Offset, filters.Limit);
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

    private static bool Matches(HistoryRunSummary row, HistoryListFilters filters)
    {
        if (filters.Strategies.Count > 0
            && (row.Strategy == null || !filters.Strategies.Any(value =>
                    row.Strategy.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0)))
        {
            return false;
        }
        if (filters.Statuses.Count > 0 && !filters.Statuses.Any(value =>
                string.Equals(value, row.Status, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }
        if (filters.Parameter.HasValue)
        {
            var wanted = filters.Parameter.Value;
            if (!row.Parameters.TryGetValue(wanted.Key, out var actual)
                || !string.Equals(actual, wanted.Value, StringComparison.Ordinal))
            {
                return false;
            }
        }
        if (filters.ResultHash != null && (row.ResultHash == null
            || !row.ResultHash.StartsWith(filters.ResultHash, StringComparison.Ordinal)))
        {
            return false;
        }
        if (filters.SourceHash != null && (row.SourceHash == null
            || !row.SourceHash.StartsWith(filters.SourceHash, StringComparison.Ordinal)))
        {
            return false;
        }
        if (filters.HasDateFilter)
        {
            // Unknown dates never satisfy a bounded date filter.
            // Date filters apply to recorded run timestamps; a config interval is not a substitute
            // for an unknown run date.
            var start = row.StartedUtc;
            var end = row.CompletedUtc;
            if (!start.HasValue && !end.HasValue)
            {
                return false;
            }
            if (filters.From.HasValue && end.HasValue && end.Value < filters.From.Value)
            {
                return false;
            }
            if (filters.To.HasValue && start.HasValue && start.Value >= filters.To.Value)
            {
                return false;
            }
            if (filters.From.HasValue && !end.HasValue && start.HasValue && start.Value < filters.From.Value)
            {
                return false;
            }
            if (filters.To.HasValue && !start.HasValue && end.HasValue && end.Value >= filters.To.Value)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Total ordering: every key chain ends in the id, independent of filesystem order.</summary>
    internal static IReadOnlyList<HistoryRunSummary> ApplySort(
        IEnumerable<HistoryRunSummary> rows, string sort)
    {
        var key = string.IsNullOrWhiteSpace(sort) ? DefaultSort : sort;
        return key switch
        {
            "id-asc" => rows.OrderBy(row => row.Id, StringComparer.Ordinal).ToArray(),
            "id-desc" => rows.OrderByDescending(row => row.Id, StringComparer.Ordinal).ToArray(),
            "strategy-asc" => rows.OrderBy(row => row.Strategy ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ThenBy(row => row.Id, StringComparer.Ordinal).ToArray(),
            "strategy-desc" => rows.OrderByDescending(row => row.Strategy ?? string.Empty,
                    StringComparer.OrdinalIgnoreCase)
                .ThenBy(row => row.Id, StringComparer.Ordinal).ToArray(),
            "status-asc" => rows.OrderBy(row => row.Status ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ThenBy(row => row.Id, StringComparer.Ordinal).ToArray(),
            "status-desc" => rows.OrderByDescending(row => row.Status ?? string.Empty,
                    StringComparer.OrdinalIgnoreCase)
                .ThenBy(row => row.Id, StringComparer.Ordinal).ToArray(),
            "date-asc" => rows.OrderBy(row => (row.StartedUtc ?? row.CompletedUtc) ?? DateTimeOffset.MinValue)
                .ThenBy(row => (row.CompletedUtc ?? row.StartedUtc) ?? DateTimeOffset.MinValue)
                .ThenBy(row => row.Id, StringComparer.Ordinal).ToArray(),
            _ => rows.OrderByDescending(row => (row.StartedUtc ?? row.CompletedUtc) ?? DateTimeOffset.MinValue)
                .ThenByDescending(row => (row.CompletedUtc ?? row.StartedUtc) ?? DateTimeOffset.MinValue)
                .ThenBy(row => row.Id, StringComparer.Ordinal).ToArray()
        };
    }
}
