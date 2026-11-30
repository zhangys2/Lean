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
    private static readonly HashSet<string> KnownStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "completed", "failed", "infeasible", "out-of-sample", "holdout",
        "error", "canceled", "cancelled", "skipped", "notstarted", "running", "queued"
    };
    private const long OutOfSampleOrderBase = 2_000_000L;

    private readonly RootedPathResolver _resolver;
    private readonly string _resultsRoot;
    private readonly ResultImportOptions _options;

    /// <summary>Counts attempt objects actually constructed; the run list must leave this at zero.</summary>
    internal int AttemptsMaterialized { get; private set; }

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
            if (TryImportMetadata(id, out var metadata, out var reason))
            {
                entries.Add(new OptimizerListEntry(
                    id, $"{id} · {metadata.ObjectiveName ?? "objective not recorded"}",
                    "available", metadata.ObjectiveName, metadata.ObjectiveUnit,
                    metadata.CandidateCount, metadata.WalkForwardWindows.Count, null));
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

    public bool TryImportMetadata(string id, out OptimizerMetadata metadata, out string reason)
    {
        try
        {
            metadata = ImportMetadata(id);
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
            metadata = null;
            reason = exception switch
            {
                OptimizerUnavailableException unavailable => unavailable.Reason,
                ResultLimitException limit => limit.Message,
                _ => "import failed"
            };
            return false;
        }
    }

    private sealed record ResolvedRun(
        string Id, string ConfiguredRun, string RunDirectory,
        string Table, string ConfiguredTable,
        string Grid, string ConfiguredGrid,
        string WalkForward, string ConfiguredWalkForward);

    private ResolvedRun Resolve(string id)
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
        var table = FindTable(id, runDirectory, configuredRun)
                    ?? throw new OptimizerUnavailableException("optimizerTable", NoArtifacts);
        var grid = FindOptional(id, runDirectory, configuredRun, "exported-grid.json")
                   ?? FindOptional(id, runDirectory, configuredRun, "parameter-export.json");
        var walkForward = FindOptional(id, runDirectory, configuredRun, "wl-walk-forward-summary.json");
        return new ResolvedRun(
            id, configuredRun, runDirectory,
            table, Path.Combine(configuredRun, Path.GetRelativePath(runDirectory, table)),
            grid, grid == null ? null : Path.Combine(configuredRun, Path.GetRelativePath(runDirectory, grid)),
            walkForward,
            walkForward == null ? null : Path.Combine(configuredRun, Path.GetRelativePath(runDirectory, walkForward)));
    }

    private (string objectiveName, string objectiveUnit, string warning, string[] gridNames) ReadGridInfo(ResolvedRun run)
    {
        string objectiveName = null;
        string objectiveUnit = null;
        string warning = null;
        var gridNames = Array.Empty<string>();
        if (run.Grid != null)
        {
            using var gridDocument = LoadJson(run.Grid, run.ConfiguredGrid, _options.MaxCandidateProbeBytes, "optimizer grid");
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
        return (objectiveName, objectiveUnit, warning, gridNames);
    }

    private static void ApplyTableMetadata(JsonElement root, ref string objectiveName,
        ref string objectiveUnit, ref string warning)
    {
        objectiveName ??= StringOf(Property(root, "objective", "Objective"));
        objectiveUnit ??= StringOf(Property(root, "objectiveUnit", "ObjectiveUnit"))
                          ?? StringOf(Property(root, "unit", "Unit"));
        warning ??= StringOf(Property(root, "nativeSelectionWarning", "NativeSelectionWarning"))
                    ?? StringOf(Property(root, "selectionWarning", "SelectionWarning"));
    }

    private IReadOnlyList<WalkForwardWindow> ReadWindowsOrEmpty(ResolvedRun run) =>
        run.WalkForward == null
            ? Array.Empty<WalkForwardWindow>()
            : ReadWindows(run.WalkForward, run.ConfiguredWalkForward);

    public OptimizerDocument Import(string id)
    {
        var run = Resolve(id);
        var gridInfo = ReadGridInfo(run);
        var objectiveName = gridInfo.objectiveName;
        var objectiveUnit = gridInfo.objectiveUnit;
        var warning = gridInfo.warning;
        using var tableDocument = LoadJson(run.Table, run.ConfiguredTable, _options.MaxResultJsonBytes, "optimizer table");
        var root = tableDocument.RootElement;
        ApplyTableMetadata(root, ref objectiveName, ref objectiveUnit, ref warning);
        var attempts = ReadAttempts(root);
        var windows = ReadWindowsOrEmpty(run);
        var parameterNames = gridInfo.gridNames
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

    /// <summary>Metadata only: no attempt list is parsed or returned.</summary>
    public OptimizerMetadata ImportMetadata(string id)
    {
        var run = Resolve(id);
        var gridInfo = ReadGridInfo(run);
        var objectiveName = gridInfo.objectiveName;
        var objectiveUnit = gridInfo.objectiveUnit;
        var warning = gridInfo.warning;
        using var tableDocument = LoadJson(run.Table, run.ConfiguredTable, _options.MaxResultJsonBytes, "optimizer table");
        var root = tableDocument.RootElement;
        ApplyTableMetadata(root, ref objectiveName, ref objectiveUnit, ref warning);
        var (candidateCount, axisValues, axisSortValues, parameterNames) = ReadMetadataRows(root, gridInfo.gridNames);
        return new OptimizerMetadata(
            id, "available", ProvisionalContract, objectiveName, objectiveUnit, warning,
            parameterNames, axisValues.Keys.OrderBy(key => key, StringComparer.Ordinal).ToArray(),
            axisValues, axisSortValues, candidateCount, ReadWindowsOrEmpty(run));
    }

    /// <summary>Parses only the requested page; the full attempt list is never materialized.</summary>
    public OptimizerPage ImportPage(string id, int offset, int limit)
    {
        var run = Resolve(id);
        using var tableDocument = LoadJson(run.Table, run.ConfiguredTable, _options.MaxResultJsonBytes, "optimizer table");
        var root = tableDocument.RootElement;
        if (!root.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array)
        {
            throw new OptimizerUnavailableException("optimizerTable", "optimizer table has no rows array");
        }
        var total = rows.GetArrayLength();
        if (total > _options.MaxRows)
        {
            throw new ResultLimitException($"optimizer table exceeds the configured {_options.MaxRows} row limit.");
        }
        var start = Math.Clamp(offset, 0, total);
        var count = Math.Clamp(limit, 1, Math.Max(1, _options.MaxRows));
        var page = new List<OptimizerAttempt>();
        var index = 0;
        foreach (var row in rows.EnumerateArray())
        {
            ValidateRowShape(row, index);
            if (index >= start && index < start + count)
            {
                page.Add(ReadAttempt(row, index));
            }
            index++;
        }
        return new OptimizerPage(page, total, start, count);
    }

    private (int count, IReadOnlyDictionary<string, IReadOnlyDictionary<string, decimal>> axisValues,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> axisSortValues,
        string[] parameterNames) ReadMetadataRows(JsonElement root, string[] gridNames)
    {
        if (!root.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array)
        {
            throw new OptimizerUnavailableException("optimizerTable", "optimizer table has no rows array");
        }
        var total = rows.GetArrayLength();
        if (total > _options.MaxRows)
        {
            throw new ResultLimitException($"optimizer table exceeds the configured {_options.MaxRows} row limit.");
        }
        var names = new HashSet<string>(gridNames, StringComparer.Ordinal);
        var values = new Dictionary<string, Dictionary<string, decimal>>(StringComparer.Ordinal);
        var sortValues = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        var index = 0;
        foreach (var row in rows.EnumerateArray())
        {
            ValidateRowShape(row, index);
            var parameters = ReadStringMap(Property(row, "parameters", "Parameters"));
            foreach (var pair in parameters)
            {
                names.Add(pair.Key);
                if (IsUsableRow(row) && TryNumeric(pair.Value, out var numeric))
                {
                    if (!values.TryGetValue(pair.Key, out var byValue))
                    {
                        byValue = new Dictionary<string, decimal>(StringComparer.Ordinal);
                        values[pair.Key] = byValue;
                    }
                    byValue[pair.Value] = numeric;
                    if (!sortValues.TryGetValue(pair.Key, out var bySortValue))
                    {
                        bySortValue = new Dictionary<string, string>(StringComparer.Ordinal);
                        sortValues[pair.Key] = bySortValue;
                    }
                    bySortValue[pair.Value] = numeric.ToString(CultureInfo.InvariantCulture);
                }
            }
            index++;
        }
        var axisValues = values.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyDictionary<string, decimal>)pair.Value,
            StringComparer.Ordinal);
        var axisSortValues = sortValues.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyDictionary<string, string>)pair.Value,
            StringComparer.Ordinal);
        return (total, axisValues, axisSortValues, names.OrderBy(name => name, StringComparer.Ordinal).ToArray());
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

    private static void ValidateRowShape(JsonElement row, int index)
    {
        if (row.ValueKind != JsonValueKind.Object
            || !TryInt(Property(row, "rank", "Rank"), out var rank)
            || rank < 0)
        {
            throw new OptimizerUnavailableException("optimizerTable", $"row {index} has a malformed rank");
        }
        var status = StringOf(Property(row, "processStatus", "ProcessStatus"))
                     ?? StringOf(Property(row, "status", "Status"));
        if (string.IsNullOrWhiteSpace(status))
        {
            throw new OptimizerUnavailableException("optimizerTable", $"row {index} has no status");
        }
    }

    private static bool IsUsableRow(JsonElement row)
    {
        var status = StringOf(Property(row, "processStatus", "ProcessStatus"))
                     ?? StringOf(Property(row, "status", "Status")) ?? string.Empty;
        var lowered = status.ToLowerInvariant();
        var failed = BoolOf(Property(row, "failed", "Failed")) == true
                     || lowered.Contains(FailedStatus, StringComparison.Ordinal)
                     || lowered.Contains("error", StringComparison.Ordinal);
        var infeasible = BoolOf(Property(row, "feasible", "Feasible")) == false
                         || lowered.Contains(InfeasibleStatus, StringComparison.Ordinal);
        var outOfSample = lowered.Contains(OutOfSampleStatus, StringComparison.Ordinal)
                          || lowered.Contains("holdout", StringComparison.Ordinal);
        var objective = DecimalOf(Property(row, "objective", "ObjectiveValue", "Objective"));
        return !failed && !infeasible && !outOfSample && objective != null
               && KnownStatuses.Contains(status);
    }

    private OptimizerAttempt ReadAttempt(JsonElement row, int ordinal)
    {
        ValidateRowShape(row, ordinal);
        AttemptsMaterialized++;
        var rank = Property(row, "rank", "Rank").GetInt32();
        var status = StringOf(Property(row, "processStatus", "ProcessStatus"))
                     ?? StringOf(Property(row, "status", "Status"));
        var lowered = status.ToLowerInvariant();
        var failedFlag = BoolOf(Property(row, "failed", "Failed"));
        var feasibleFlag = BoolOf(Property(row, "feasible", "Feasible"));
        var failed = failedFlag == true || lowered.Contains(FailedStatus, StringComparison.Ordinal)
                     || lowered.Contains("error", StringComparison.Ordinal);
        var infeasible = feasibleFlag == false || lowered.Contains(InfeasibleStatus, StringComparison.Ordinal);
        var outOfSample = lowered.Contains(OutOfSampleStatus, StringComparison.Ordinal)
                          || lowered.Contains("holdout", StringComparison.Ordinal);
        var objective = DecimalOf(Property(row, "objective", "ObjectiveValue", "Objective"));
        var parametersElement = Property(row, "parameters", "Parameters");
        var malformedParameters = parametersElement.ValueKind != JsonValueKind.Object;
        var parameters = ReadStringMap(parametersElement);
        var unknownStatus = !KnownStatuses.Contains(status);

        var reasons = new List<string>();
        if (objective == null) reasons.Add("objective not recorded by source");
        if (malformedParameters) reasons.Add("parameter map missing or malformed");
        if (unknownStatus) reasons.Add($"unrecognized status: {status}");
        var nonRanking = reasons.Count > 0;
        var reason = nonRanking ? string.Join("; ", reasons) : null;
        var order = outOfSample ? OutOfSampleOrderBase + rank
            : failed || infeasible || nonRanking ? FailedOrderBase + rank
            : rank;
        return new OptimizerAttempt(
            rank,
            status,
            ParametersText(parameters),
            parameters,
            objective,
            ReadStringMap(Property(row, "metrics", "Metrics")),
            failed,
            infeasible,
            outOfSample,
            nonRanking,
            reason,
            order + ordinal);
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
            attempts.Add(ReadAttempt(row, ordinal++));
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
