using System.Globalization;
using System.Text.Json;
using QuantConnect.WLStyle.Studio.Api;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.ResultImport;
using QuantConnect.WLStyle.Studio.Security;
using Contract = WLStyle.Studio.Contracts;

namespace QuantConnect.WLStyle.Studio.History;

/// <summary>Normalized filter values. All validation happens before any disk I/O.</summary>
public sealed record HistoryListFilters(
    IReadOnlyList<string> Strategies,
    DateBound? From,
    DateBound? To,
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

    private static int _importCalls;

    /// <summary>Test seam: imports performed by catalog listings, so bounded work is observable.</summary>
    internal static int ImportCalls
    {
        get => Volatile.Read(ref _importCalls);
        set => Volatile.Write(ref _importCalls, value);
    }

    /// <summary>
    /// Lists one page. Child folders are counted while they are enumerated and an over-budget root
    /// is refused before anything is imported; each run is then imported once. Result hashes are
    /// computed only for the returned page (or for every row when filtering by result hash).
    /// </summary>
    public HistoryListPage List(HistoryListFilters filters)
    {
        var root = RootedPathResolver.Canonicalize(_roots.Results);
        var ids = new List<string>();
        foreach (var directory in ResultFileAccess.EnumerateDirectories(root))
        {
            var id = Path.GetFileName(directory);
            if (RunEligibility.IsReservedName(id) || !ResultsEndpoints.IsSafeId(id))
            {
                continue;
            }
            if (ids.Count >= HistoryBounds.MaxScannedRuns)
            {
                throw new HistoryQueryException("filter",
                    $"the results root holds more than {HistoryBounds.MaxScannedRuns} runs; it is too broad to list");
            }
            ids.Add(id);
        }

        using var rootFd = NativeRunFs.Supported ? TryOpenRoot(root) : null;
        var rows = new List<HistoryRunSummary>();
        var artifacts = new Dictionary<string, IReadOnlyList<Contract.ArtifactReference>>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            try
            {
                _resolver.Resolve(StudioRootPaths.NameOfResults, id);
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or ArgumentException)
            {
                continue;
            }

            Interlocked.Increment(ref _importCalls);
            var imported = _importer.TryImport(id, out var document) && document != null;
            var ownership = Ownership(rootFd, id);
            var (deletable, deleteReason) = DeleteOffer(ownership, imported ? document : null);
            // A Studio workspace run records its compiled sources' aggregate hash in its own
            // manifest; the imported result document never carries a source revision.
            var recordedSourceHash = TryReadWorkspaceSourceHash(rootFd, id);
            HistoryRunSummary row;
            if (!imported)
            {
                row = new HistoryRunSummary(
                    id, null, "unavailable", null, null,
                    null, null, new Dictionary<string, string>(StringComparer.Ordinal),
                    null, recordedSourceHash,
                    recordedSourceHash == null ? ResultImporter.NotRecorded : null, "unavailable",
                    "The result document could not be imported; no source file was changed.",
                    deletable, deleteReason);
                if (filters.Parameter.HasValue)
                {
                    continue;
                }
            }
            else
            {
                artifacts[id] = document.Artifacts;
                var revision = document.Strategy.SourceRevision;
                var sourceHash = revision?.Value ?? recordedSourceHash;
                var (parameters, parametersTruncated) = CapParameters(document.Strategy.Parameters);
                row = new HistoryRunSummary(
                    id, Cap(document.Strategy.Name), document.Run.Status,
                    document.Run.StartedUtc, document.Run.CompletedUtc,
                    document.Configuration.StartDate, document.Configuration.EndDate,
                    parameters,
                    filters.ResultHash == null
                        ? null
                        : HistoryArtifactHash.Compute(_roots, id, document.Artifacts, _hashLimit),
                    sourceHash,
                    sourceHash != null
                        ? null
                        : string.IsNullOrEmpty(revision?.Reason) ? ResultImporter.NotRecorded : revision.Reason,
                    document.ScoreCard.Availability, document.ScoreCard.Reason,
                    deletable, deleteReason, parametersTruncated);
                // Parameter filters match the recorded value, not the display copy.
                if (filters.Parameter.HasValue && !MatchesParameter(document.Strategy.Parameters, filters.Parameter.Value))
                {
                    continue;
                }
            }
            if (Matches(row, filters))
            {
                rows.Add(row);
            }
        }

        var sorted = ApplySort(rows, filters.Sort ?? DefaultSort);
        var materialized = new List<HistoryRunSummary>();
        foreach (var row in sorted.Skip(filters.Offset).Take(filters.Limit))
        {
            materialized.Add(row.ResultHash != null || !artifacts.TryGetValue(row.Id, out var references)
                ? row
                : row with { ResultHash = HistoryArtifactHash.Compute(_roots, row.Id, references, _hashLimit) });
        }
        return new HistoryListPage(materialized, sorted.Count, filters.Offset, filters.Limit);
    }

    private static Fd TryOpenRoot(string root)
    {
        try
        {
            return NativeRunFs.OpenDirectory(root);
        }
        catch (NativeFsException)
        {
            return null;
        }
    }

    /// <summary>
    /// The aggregate source hash a Studio workspace run recorded in its own manifest; null when
    /// the folder has no readable manifest or no valid workspace source record. Read handle-
    /// relative without following links, bounded like the eligibility read. History keeps its own
    /// copy of the hash rule so it does not reference the Backtests namespace.
    /// </summary>
    private static string TryReadWorkspaceSourceHash(Fd rootFd, string id)
    {
        if (rootFd == null)
        {
            return null;
        }
        try
        {
            using var run = NativeRunFs.OpenDirectoryAt(rootFd, id);
            using var fd = NativeRunFs.OpenFileAt(run, RunEligibility.ManifestName);
            using var stream = NativeRunFs.ReadStream(fd);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
            {
                if (buffer.Length + read > RunEligibility.MaxManifestBytes)
                {
                    return null;
                }
                buffer.Write(chunk, 0, read);
            }
            using var document = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 64 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!string.Equals(property.Name, "workspaceSource", StringComparison.OrdinalIgnoreCase)
                    || property.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                foreach (var field in property.Value.EnumerateObject())
                {
                    if (string.Equals(field.Name, "aggregateHash", StringComparison.OrdinalIgnoreCase)
                        && field.Value.ValueKind == JsonValueKind.String)
                    {
                        var hash = field.Value.GetString();
                        return IsLowerHexHash(hash) ? hash : null;
                    }
                }
                return null;
            }
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool IsLowerHexHash(string value) =>
        value != null && value.Length == 64
        && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>Null when the folder has no ownership sentinel (or delete is unsupported here).</summary>
    private static EligibilityVerdict Ownership(Fd rootFd, string id)
    {
        if (rootFd == null)
        {
            return EligibilityVerdict.NotARun("delete is unavailable on this platform");
        }
        try
        {
            using var run = NativeRunFs.OpenDirectoryAt(rootFd, id);
            return RunEligibility.ReadOwnership(run, id);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return EligibilityVerdict.NotARun("the folder could not be inspected");
        }
    }

    /// <summary>
    /// List <c>deletable</c> means the run is terminal enough to ask for a confirmation token
    /// (owned terminal statuses, or an imported Completed result). Confirmation may still refuse
    /// (symlink/special/hard-linked file, over budget, process activity, fingerprint drift).
    /// </summary>
    private static (bool, string) DeleteOffer(EligibilityVerdict ownership, Contract.StudioResultDocument document)
    {
        if (ownership != null)
        {
            return ownership.Eligible ? (true, null) : (false, ownership.Reason);
        }
        if (document == null)
        {
            return (false, "the folder is not an importable Lean result");
        }
        return string.Equals(document.Run.Status, "Completed", StringComparison.Ordinal)
            ? (true, null)
            : (false, "only completed results can be deleted");
    }

    private static (IReadOnlyDictionary<string, string>, bool) CapParameters(IReadOnlyDictionary<string, string> source)
    {
        var capped = new Dictionary<string, string>(StringComparer.Ordinal);
        var truncated = false;
        foreach (var pair in source.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (capped.Count >= HistoryBounds.MaxListParameters)
            {
                truncated = true;
                break;
            }
            var key = Cap(pair.Key);
            var value = Cap(pair.Value);
            truncated |= !ReferenceEquals(key, pair.Key) || !ReferenceEquals(value, pair.Value);
            capped[key] = value;
        }
        return (capped, truncated);
    }

    /// <summary>Bounded display text; the original is never rewritten.</summary>
    internal static string Cap(string value) =>
        value == null || value.Length <= HistoryBounds.MaxTextLength
            ? value
            : value[..HistoryBounds.MaxTextLength] + "…";

    private static bool MatchesParameter(IReadOnlyDictionary<string, string> parameters, KeyValuePair<string, string> wanted) =>
        parameters.TryGetValue(wanted.Key, out var actual) && string.Equals(actual, wanted.Value, StringComparison.Ordinal);

    public Contract.StudioResultDocument Load(string id)
    {
        if (!ResultsEndpoints.IsSafeId(id))
        {
            throw new UnauthorizedAccessException("A run id must be a single result folder name.");
        }
        if (RunEligibility.IsReservedName(id))
        {
            throw new ResultNotFoundException($"Result folder '{id}' is not a run.");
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
            // A run matches when its recorded [start, end] interval overlaps the filter. A run with
            // only one recorded timestamp is treated as that instant; unknown dates never match.
            var start = row.StartedUtc ?? row.CompletedUtc;
            var end = row.CompletedUtc ?? row.StartedUtc;
            if (!start.HasValue || !end.HasValue)
            {
                return false;
            }
            if (filters.From.HasValue && !filters.From.Value.AdmitsAtOrAfter(end.Value))
            {
                return false;
            }
            if (filters.To.HasValue && !filters.To.Value.AdmitsAtOrBefore(start.Value))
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
