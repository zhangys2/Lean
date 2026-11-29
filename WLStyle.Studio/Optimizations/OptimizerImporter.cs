using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.ResultImport;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.OptimizerImport;

/// <summary>The named optimizer section was present but could not be normalized.</summary>
public sealed class OptimizerUnavailableException : Exception
{
    public OptimizerUnavailableException(string section, string reason, Exception inner = null)
        : base(reason, inner)
    {
        Section = section;
        Reason = reason;
    }

    public string Section { get; }
    public string Reason { get; }
}

/// <summary>
/// Read-only normalizer for optimizer output beneath the configured results root. It never
/// launches an optimization, never writes a source artifact, and keeps producer ranks and raw
/// parameter strings verbatim.
/// </summary>
public sealed class OptimizerImporter
{
    public const string ProvisionalContract = "provisional-pr-9";
    public const string NoArtifacts = "optimizer table artifact not present";
    public const string FailedStatus = "failed";
    public const string InfeasibleStatus = "infeasible";
    public const string OutOfSampleStatus = "out-of-sample";
    /// <summary>Matches ResultsEndpoints.MaxReflectedIdLength; longer ids are rejected before IO.</summary>
    public const int MaxIdLength = 128;

    private const long FailedOrderBase = 1_000_000L;
    private const long OutOfSampleOrderBase = 2_000_000L;

    private readonly RootedPathResolver _resolver;
    private readonly string _resultsRoot;
    private readonly ResultImportOptions _options;

    public OptimizerImporter(StudioRootPaths roots, RootedPathResolver resolver)
        : this(roots, resolver, new ResultImportOptions())
    {
    }

    public OptimizerImporter(StudioRootPaths roots, RootedPathResolver resolver, IConfiguration configuration)
        : this(roots, resolver, ResultImportOptions.From(configuration))
    {
    }

    internal OptimizerImporter(StudioRootPaths roots, RootedPathResolver resolver, ResultImportOptions options)
    {
        ArgumentNullException.ThrowIfNull(roots);
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _resultsRoot = RootedPathResolver.Canonicalize(roots.Results);
        _options = options ?? new ResultImportOptions();
    }

    /// <summary>Parses a raw grid value strictly for sorting/axes; the original string is retained.</summary>
    public static bool TryNumeric(string raw, out decimal value)
    {
        value = default;
        return !string.IsNullOrWhiteSpace(raw)
               && decimal.TryParse(raw, NumberStyles.Float | NumberStyles.AllowThousands,
                   CultureInfo.InvariantCulture, out value);
    }

    public IReadOnlyList<OptimizerListEntry> List()
    {
        var entries = new List<OptimizerListEntry>();
        foreach (var directory in ResultFileAccess.EnumerateDirectories(_resultsRoot))
        {
            var id = Path.GetFileName(directory);
            if (string.IsNullOrEmpty(id) || id.StartsWith(".", StringComparison.Ordinal))
            {
                continue;
            }
            try
            {
                _resolver.Resolve(StudioRootPaths.NameOfResults, id);
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
            if (TryImport(id, out var document, out var reason))
            {
                entries.Add(new OptimizerListEntry(
                    id, $"{id} · {document.ObjectiveName ?? "objective not recorded"}",
                    "available", document.ObjectiveName, document.ObjectiveUnit,
                    document.Attempts.Count, document.WalkForwardWindows.Count, null));
            }
            else
            {
                entries.Add(new OptimizerListEntry(id, id, "unavailable", null, null, 0, 0, reason));
            }
        }
        return entries;
    }

    public bool TryImport(string id, out OptimizerDocument document, out string reason)
    {
        try
        {
            document = Import(id);
            reason = null;
            return true;
        }
        catch (Exception exception) when (exception is OptimizerUnavailableException
                                          or ResultNotFoundException
                                          or ResultLimitException
                                          or UnauthorizedAccessException
                                          or JsonException
                                          or FormatException
                                          or ArgumentException
                                          or IOException)
        {
            document = null;
            reason = exception switch
            {
                OptimizerUnavailableException unavailable => unavailable.Reason,
                ResultLimitException limit => limit.Message,
                _ => "import failed"
            };
            return false;
        }
    }

    public OptimizerDocument Import(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("An optimizer id is required.", nameof(id));
        }
        if (id.Length > MaxIdLength || id.Any(character => char.IsControl(character))
            || !id.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-'))
        {
            throw new UnauthorizedAccessException("An optimizer id must be a short safe folder name beneath the results root.");
        }
        if (id.Contains("..", StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("An optimizer id must be a single folder name beneath the results root.");
        }

        var configuredRun = Path.Combine(_resultsRoot, id);
        if (ResultFileAccess.IsLink(configuredRun))
        {
            throw new UnauthorizedAccessException("A symlinked optimizer folder is not importable.");
        }
        var runDirectory = _resolver.Resolve(StudioRootPaths.NameOfResults, id);
        if (!Directory.Exists(runDirectory))
        {
            throw new ResultNotFoundException($"Optimizer folder '{id}' does not exist.");
        }

        var table = FindTable(id, runDirectory, configuredRun);
        if (table == null)
        {
            throw new OptimizerUnavailableException("optimizerTable", NoArtifacts);
        }
        var configuredTable = Path.Combine(configuredRun, Path.GetRelativePath(runDirectory, table));
        var grid = FindOptional(id, runDirectory, configuredRun, "exported-grid.json")
                   ?? FindOptional(id, runDirectory, configuredRun, "parameter-export.json");
        var walkForward = FindOptional(id, runDirectory, configuredRun, "wl-walk-forward-summary.json");

        string objectiveName = null;
        string objectiveUnit = null;
        string warning = null;
        var gridNames = Array.Empty<string>();
        if (grid != null)
        {
            using var gridDocument = LoadJson(grid, Path.Combine(configuredRun, Path.GetRelativePath(runDirectory, grid)),
                _options.MaxCandidateProbeBytes, "optimizer grid");
            var criterion = Property(gridDocument.RootElement, "optimization-criterion", "optimizationCriterion");
            if (criterion.ValueKind == JsonValueKind.Object)
            {
                objectiveName = StringOf(Property(criterion, "target", "Target"));
            }
            objectiveName ??= StringOf(Property(gridDocument.RootElement, "objective", "Objective"));
            objectiveUnit = StringOf(Property(gridDocument.RootElement, "objectiveUnit", "ObjectiveUnit"))
                            ?? StringOf(Property(gridDocument.RootElement, "unit", "Unit"));
            warning = StringOf(Property(gridDocument.RootElement, "nativeSelectionWarning", "NativeSelectionWarning"))
                      ?? StringOf(Property(gridDocument.RootElement, "selectionWarning", "SelectionWarning"))
                      ?? StringOf(Property(gridDocument.RootElement, "warning", "Warning"));
            if (gridDocument.RootElement.TryGetProperty("parameters", out var parameters)
                && parameters.ValueKind == JsonValueKind.Array)
            {
                gridNames = parameters.EnumerateArray()
                    .Select(item => StringOf(Property(item, "name", "Name")))
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .ToArray();
            }
        }

        using var tableDocument = LoadJson(table, configuredTable, _options.MaxResultJsonBytes, "optimizer table");
        var root = tableDocument.RootElement;
        objectiveName ??= StringOf(Property(root, "objective", "Objective"));
        objectiveUnit ??= StringOf(Property(root, "objectiveUnit", "ObjectiveUnit"))
                          ?? StringOf(Property(root, "unit", "Unit"));
        warning ??= StringOf(Property(root, "nativeSelectionWarning", "NativeSelectionWarning"))
                    ?? StringOf(Property(root, "selectionWarning", "SelectionWarning"));

        var attempts = ReadAttempts(root);
        var windows = walkForward == null
            ? Array.Empty<WalkForwardWindow>()
            : ReadWindows(walkForward, Path.Combine(configuredRun, Path.GetRelativePath(runDirectory, walkForward)));

        var parameterNames = gridNames
            .Concat(attempts.SelectMany(attempt => attempt.Parameters.Keys))
            .Concat(windows.SelectMany(window => window.SelectedParameters.Keys))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        var ranked = attempts.Where(attempt => !attempt.IsFlagged).ToArray();
        var numericAxes = parameterNames.Where(name =>
            ranked.Length > 0 && ranked.All(attempt =>
                attempt.Parameters.TryGetValue(name, out var raw) && TryNumeric(raw, out _)))
            .ToArray();

        return new OptimizerDocument(
            id, "available", ProvisionalContract, objectiveName, objectiveUnit, warning,
            parameterNames, numericAxes, attempts, windows);
    }

    private string FindTable(string id, string runDirectory, string configuredRun)
    {
        var named = FindOptional(id, runDirectory, configuredRun, "wl-optimization-table.json")
                    ?? FindOptional(id, runDirectory, configuredRun, "optimization-table.json");
        if (named != null)
        {
            return named;
        }
        // Real P4 output names window folders "window-00"; accept any immediate child directory
        // rather than only the provisional "wl-window-" spelling.
        foreach (var directory in ResultFileAccess.EnumerateDirectories(runDirectory))
        {
            var configuredDirectory = Path.Combine(configuredRun, Path.GetRelativePath(runDirectory, directory));
            if (ResultFileAccess.IsLink(directory) || ResultFileAccess.IsLink(configuredDirectory))
            {
                continue;
            }
            var candidate = ResultFileAccess.EnumerateFiles(directory, "wl-optimization-table.json").FirstOrDefault();
            if (candidate != null)
            {
                return candidate;
            }
        }
        return null;
    }

    private string FindOptional(string id, string runDirectory, string configuredRun, string fileName)
    {
        var candidate = ResultFileAccess.EnumerateFiles(runDirectory, fileName).FirstOrDefault();
        if (candidate == null)
        {
            return null;
        }
        var configuredCandidate = Path.Combine(configuredRun, Path.GetRelativePath(runDirectory, candidate));
        if (ResultFileAccess.IsLink(candidate) || ResultFileAccess.IsLink(configuredCandidate))
        {
            throw new UnauthorizedAccessException($"A symlinked optimizer artifact is not importable in '{id}'.");
        }
        return candidate;
    }

    private JsonDocument LoadJson(string path, string configuredPath, long limit, string label)
    {
        if (ResultFileAccess.IsLink(path) || ResultFileAccess.IsLink(configuredPath))
        {
            throw new UnauthorizedAccessException($"A symlinked {label} is not importable.");
        }
        var stream = ResultFileAccess.OpenRead(path, _resultsRoot);
        try
        {
            if (stream.Length > limit)
            {
                throw new ResultLimitException($"{label} exceeds the configured {limit} byte limit.");
            }
            var bounded = new BoundedReadStream(stream, limit, $"{label} exceeds the configured {limit} byte limit.");
            stream = null;
            using (bounded)
            {
                return JsonDocument.Parse(bounded, new JsonDocumentOptions
                {
                    MaxDepth = _options.MaxJsonDepth,
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                });
            }
        }
        finally
        {
            stream?.Dispose();
        }
    }

    private IReadOnlyList<OptimizerAttempt> ReadAttempts(JsonElement root)
    {
        if (!root.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array)
        {
            throw new OptimizerUnavailableException("optimizerTable", "optimizer table has no rows array");
        }
        if (rows.GetArrayLength() > _options.MaxRows)
        {
            throw new ResultLimitException(
                $"optimizer table exceeds the configured {_options.MaxRows} row limit.");
        }

        var attempts = new List<OptimizerAttempt>();
        var ordinal = 0;
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object
                || !TryInt(Property(row, "rank", "Rank"), out var rank)
                || rank < 0)
            {
                throw new OptimizerUnavailableException("optimizerTable", "optimizer table has a malformed row");
            }
            var status = StringOf(Property(row, "processStatus", "ProcessStatus"))
                         ?? StringOf(Property(row, "status", "Status"));
            if (string.IsNullOrWhiteSpace(status))
            {
                throw new OptimizerUnavailableException("optimizerTable", "optimizer row has no status");
            }

            var lowered = status.ToLowerInvariant();
            var failedFlag = BoolOf(Property(row, "failed", "Failed"));
            var feasibleFlag = BoolOf(Property(row, "feasible", "Feasible"));
            var failed = failedFlag == true || lowered.Contains(FailedStatus, StringComparison.Ordinal)
                         || lowered.Contains("error", StringComparison.Ordinal);
            var infeasible = feasibleFlag == false || lowered.Contains(InfeasibleStatus, StringComparison.Ordinal);
            var outOfSample = lowered.Contains(OutOfSampleStatus, StringComparison.Ordinal)
                              || lowered.Contains("holdout", StringComparison.Ordinal);
            var objective = DecimalOf(Property(row, "objective", "ObjectiveValue", "Objective"));
            var nonRanking = objective == null;
            var reason = nonRanking ? "objective not recorded by source" : null;
            var order = outOfSample ? OutOfSampleOrderBase + rank
                : failed || infeasible || nonRanking ? FailedOrderBase + rank
                : rank;
            attempts.Add(new OptimizerAttempt(
                rank,
                status,
                ParametersText(ReadStringMap(Property(row, "parameters", "Parameters"))),
                ReadStringMap(Property(row, "parameters", "Parameters")),
                objective,
                ReadStringMap(Property(row, "metrics", "Metrics")),
                failed,
                infeasible,
                outOfSample,
                nonRanking,
                reason,
                order + ordinal++));
        }
        return attempts.OrderBy(attempt => attempt.DisplayOrder).ToArray();
    }

    private IReadOnlyList<WalkForwardWindow> ReadWindows(string path, string configuredPath)
    {
        using var document = LoadJson(path, configuredPath, _options.MaxCandidateProbeBytes, "walk-forward summary");
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new OptimizerUnavailableException("walkForward", "walk-forward summary is not an array");
        }
        var windows = new List<WalkForwardWindow>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !TryInt(Property(item, "Index", "index"), out var index))
            {
                throw new OptimizerUnavailableException("walkForward", "walk-forward window has no valid index");
            }
            var inSample = Property(item, "inSample", "InSample");
            var outOfSample = Property(item, "outOfSample", "OutOfSample");
            var inSampleStart = DateOf(Property(inSample, "start", "Start"));
            var inSampleEnd = DateOf(Property(inSample, "endExclusive", "EndExclusive"));
            var inSampleLeanEnd = DateOf(Property(inSample, "leanEnd", "LeanEnd"));
            var outOfSampleStart = DateOf(Property(outOfSample, "start", "Start"));
            var outOfSampleEnd = DateOf(Property(outOfSample, "endExclusive", "EndExclusive"));
            var outOfSampleLeanEnd = DateOf(Property(outOfSample, "leanEnd", "LeanEnd"));
            if (inSampleStart == null || inSampleEnd == null || inSampleLeanEnd == null
                || outOfSampleStart == null || outOfSampleEnd == null || outOfSampleLeanEnd == null)
            {
                throw new OptimizerUnavailableException("walkForward", "walk-forward window has an invalid date");
            }
            windows.Add(new WalkForwardWindow(
                index,
                inSampleStart.Value,
                inSampleEnd.Value,
                inSampleLeanEnd.Value,
                outOfSampleStart.Value,
                outOfSampleEnd.Value,
                outOfSampleLeanEnd.Value,
                ReadStringMap(Property(item, "selectedParameters", "SelectedParameters")),
                DecimalOf(Property(item, "inSampleAnnualReturn", "InSampleAnnualReturn")),
                DecimalOf(Property(item, "outOfSampleAnnualReturn", "OutOfSampleAnnualReturn")),
                DecimalOf(Property(item, "efficiencyRatio", "EfficiencyRatio"))));
        }
        return windows.OrderBy(window => window.Index).ToArray();
    }

    private static JsonElement Property(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return default;
        }
        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null)
            {
                return value;
            }
        }
        return default;
    }

    private static string StringOf(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => element.GetRawText(),
        _ => null
    };

    private static bool TryInt(JsonElement element, out int value)
    {
        value = 0;
        return element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out value);
    }

    private static bool? BoolOf(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null
    };

    private static decimal? DecimalOf(JsonElement element)
    {
        return element.ValueKind == JsonValueKind.Number && element.TryGetDecimal(out var value) ? value : null;
    }

    private static DateOnly? DateOf(JsonElement element)
    {
        var text = StringOf(element);
        return DateOnly.TryParse(text, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static IReadOnlyDictionary<string, string> ReadStringMap(JsonElement element)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (element.ValueKind != JsonValueKind.Object)
        {
            return values;
        }
        foreach (var property in element.EnumerateObject())
        {
            values[property.Name] = StringOf(property.Value) ?? property.Value.GetRawText();
        }
        return values;
    }

    private static string ParametersText(IReadOnlyDictionary<string, string> parameters) =>
        string.Join(", ", parameters.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{pair.Key}={pair.Value}"));
}
