using System.Buffers;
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
    private readonly object _tableCacheLock = new();
    private CachedRun _cachedRun;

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
            if (string.IsNullOrEmpty(id) || id.StartsWith(".", StringComparison.Ordinal)) continue;
            try
            {
                var run = Resolve(id, requireTable: false);
                if (run.Tables.Count == 0 && run.WalkForward == null && run.WalkForwardReason == null) continue;
                if (run.Tables.Count == 0)
                {
                    entries.Add(new OptimizerListEntry(id, id, "unavailable", null, null, null, 0,
                        run.WalkForwardReason ?? NoArtifacts));
                    continue;
                }
                var objectiveName = (string)null;
                var objectiveUnit = (string)null;
                var hasRows = true;
                var rowCount = 0;
                var objectiveNameConflict = false;
                var objectiveUnitConflict = false;
                foreach (var table in run.Tables)
                {
                    var currentHeader = ReadTableHeader(table.Path, table.ConfiguredPath);
                    if (currentHeader.RowCount > _options.MaxRows - rowCount)
                    {
                        throw new ResultLimitException(
                            $"optimizer table exceeds the configured {_options.MaxRows} row limit.");
                    }
                    rowCount += currentHeader.RowCount;
                    if (currentHeader.ObjectiveName != null)
                    {
                        if (objectiveName == null) objectiveName = currentHeader.ObjectiveName;
                        else if (!string.Equals(objectiveName, currentHeader.ObjectiveName, StringComparison.Ordinal))
                            objectiveNameConflict = true;
                    }
                    if (currentHeader.ObjectiveUnit != null)
                    {
                        if (objectiveUnit == null) objectiveUnit = currentHeader.ObjectiveUnit;
                        else if (!string.Equals(objectiveUnit, currentHeader.ObjectiveUnit, StringComparison.Ordinal))
                            objectiveUnitConflict = true;
                    }
                    hasRows &= currentHeader.HasRows;
                }
                var header = new OptimizerTableHeader(objectiveName, objectiveUnit, hasRows, rowCount);
                if (!header.HasRows)
                {
                    entries.Add(new OptimizerListEntry(id, id, "unavailable", null, null, null, 0,
                        "optimizer table has no rows array"));
                    continue;
                }
                var grid = ReadGridInfo(run);
                var windows = ReadWindowsOrEmpty(run).Windows;
                objectiveName ??= grid.objectiveName;
                objectiveUnit ??= grid.objectiveUnit;
                var objectiveLabel = objectiveName ?? "objective not recorded";
                if (objectiveNameConflict || objectiveUnitConflict)
                {
                    objectiveLabel += " (window metadata conflict)";
                }
                entries.Add(new OptimizerListEntry(
                    id, $"{id} · {objectiveLabel}",
                    "available", objectiveName, objectiveUnit, null, windows.Count, null));
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or ResultNotFoundException)
            {
                continue;
            }
            catch (Exception exception) when (exception is OptimizerUnavailableException
                                              or ResultLimitException
                                              or JsonException
                                              or FormatException
                                              or ArgumentException
                                              or IOException)
            {
                var reason = exception switch
                {
                    OptimizerUnavailableException unavailable => unavailable.Reason,
                    ResultLimitException limit => limit.Message,
                    JsonException => "optimizer table header is malformed",
                    _ => "optimizer table header could not be read"
                };
                entries.Add(new OptimizerListEntry(id, id, "unavailable", null, null, null, 0, reason));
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

    private sealed record ResolvedTable(int? WindowIndex, string Path, string ConfiguredPath, DateTime LastWriteTimeUtc, long Length);
    private sealed record CachedTable(ResolvedTable Source, JsonElement Root);
    private sealed record CachedRun(string Id, string RunDirectory, IReadOnlyList<CachedTable> Tables);
    private sealed record OptimizerTableHeader(string ObjectiveName, string ObjectiveUnit, bool HasRows, int RowCount);

    private bool IsCachedRun(CachedRun cached, ResolvedRun run)
    {
        if (cached == null || cached.Id != run.Id || cached.RunDirectory != run.RunDirectory
            || cached.Tables.Count != run.Tables.Count) return false;
        for (var index = 0; index < cached.Tables.Count; index++)
        {
            if (cached.Tables[index].Source != run.Tables[index]) return false;
        }
        return true;
    }

    private IReadOnlyList<CachedTable> GetCachedTables(ResolvedRun run)
    {
        lock (_tableCacheLock)
        {
            if (IsCachedRun(_cachedRun, run)) return _cachedRun.Tables;
        }
        var tables = new List<CachedTable>(run.Tables.Count);
        foreach (var table in run.Tables)
        {
            using var document = LoadJson(table.Path, table.ConfiguredPath, _options.MaxResultJsonBytes, "optimizer table");
            tables.Add(new CachedTable(table, document.RootElement.Clone()));
        }
        var parsed = tables.ToArray();
        lock (_tableCacheLock)
        {
            if (IsCachedRun(_cachedRun, run)) return _cachedRun.Tables;
            _cachedRun = new CachedRun(run.Id, run.RunDirectory, parsed);
            return parsed;
        }
    }

    private OptimizerTableHeader ReadTableHeader(string path, string configuredPath)
    {
        if (ResultFileAccess.IsLink(path) || ResultFileAccess.IsLink(configuredPath))
        {
            throw new UnauthorizedAccessException("A symlinked optimizer table is not importable.");
        }
        using var source = ResultFileAccess.OpenRead(path, _resultsRoot);
        using var bounded = new BoundedReadStream(source, _options.MaxResultJsonBytes,
            $"optimizer table exceeds the configured {_options.MaxResultJsonBytes} byte limit.");
        var maximum = (int)Math.Clamp(_options.MaxResultJsonBytes, 1, int.MaxValue);
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Min(8192, maximum));
        try
        {
            var buffered = 0;
            var state = new JsonReaderState(new JsonReaderOptions
            {
                MaxDepth = _options.MaxJsonDepth,
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            var rootSeen = false;
            var awaitingRowsArray = false;
            var hasRows = false;
            var inRowsArray = false;
            var rowActive = false;
            var rowIndex = 0;
            var pendingRowField = 0;
            const int rankField = 1;
            const int rankUpperField = 2;
            const int processStatusField = 3;
            const int processStatusUpperField = 4;
            const int statusField = 5;
            const int statusUpperField = 6;
            var rankToken = JsonTokenType.None;
            var rankUpperToken = JsonTokenType.None;
            var rankValid = false;
            var rankUpperValid = false;
            var processStatusToken = JsonTokenType.None;
            var processStatusUpperToken = JsonTokenType.None;
            var processStatusNonBlank = false;
            var processStatusUpperNonBlank = false;
            var statusToken = JsonTokenType.None;
            var statusUpperToken = JsonTokenType.None;
            var statusNonBlank = false;
            var statusUpperNonBlank = false;
            string pendingProperty = null;
            string objectiveName = null;
            string objectiveUnit = null;
            while (true)
            {
                if (buffered == buffer.Length)
                {
                    if (buffer.Length >= maximum)
                    {
                        throw new ResultLimitException($"optimizer table exceeds the configured {_options.MaxResultJsonBytes} byte limit.");
                    }
                    var larger = ArrayPool<byte>.Shared.Rent(Math.Min(maximum, Math.Max(buffer.Length + 1, buffer.Length * 2)));
                    buffer.AsSpan(0, buffered).CopyTo(larger);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }
                var bytesRead = bounded.Read(buffer, buffered, buffer.Length - buffered);
                var finalBlock = bytesRead == 0;
                var reader = new Utf8JsonReader(buffer.AsSpan(0, buffered + bytesRead), finalBlock, state);
                while (reader.Read())
                {
                    if (!rootSeen)
                    {
                        if (reader.TokenType != JsonTokenType.StartObject || reader.CurrentDepth != 0)
                        {
                            throw new JsonException("optimizer table root is not an object");
                        }
                        rootSeen = true;
                        continue;
                    }
                    if (awaitingRowsArray && reader.CurrentDepth == 1)
                    {
                        if (reader.TokenType != JsonTokenType.StartArray)
                        {
                            throw new JsonException("optimizer table rows is not an array");
                        }
                        hasRows = true;
                        awaitingRowsArray = false;
                        pendingProperty = null;
                        inRowsArray = true;
                        continue;
                    }
                    if (inRowsArray)
                    {
                        if (reader.TokenType == JsonTokenType.EndArray && reader.CurrentDepth == 1)
                        {
                            inRowsArray = false;
                            continue;
                        }
                        if (!rowActive && reader.CurrentDepth == 2)
                        {
                            if (reader.TokenType != JsonTokenType.StartObject)
                            {
                                throw new OptimizerUnavailableException("optimizerTable", $"row {rowIndex} has a malformed rank");
                            }
                            rowActive = true;
                            pendingRowField = 0;
                            rankToken = JsonTokenType.None;
                            rankUpperToken = JsonTokenType.None;
                            rankValid = false;
                            rankUpperValid = false;
                            processStatusToken = JsonTokenType.None;
                            processStatusUpperToken = JsonTokenType.None;
                            processStatusNonBlank = false;
                            processStatusUpperNonBlank = false;
                            statusToken = JsonTokenType.None;
                            statusUpperToken = JsonTokenType.None;
                            statusNonBlank = false;
                            statusUpperNonBlank = false;
                            continue;
                        }
                        if (rowActive && reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == 2)
                        {
                            var hasValidRank = rankToken is JsonTokenType.None or JsonTokenType.Null
                                ? rankUpperValid
                                : rankValid;
                            if (!hasValidRank)
                            {
                                throw new OptimizerUnavailableException("optimizerTable", $"row {rowIndex} has a malformed rank");
                            }
                            var selectedProcessStatusToken = processStatusToken is JsonTokenType.None or JsonTokenType.Null
                                ? processStatusUpperToken
                                : processStatusToken;
                            var selectedProcessStatusNonBlank = processStatusToken is JsonTokenType.None or JsonTokenType.Null
                                ? processStatusUpperNonBlank
                                : processStatusNonBlank;
                            var processStatusHasValue = selectedProcessStatusToken is JsonTokenType.String
                                or JsonTokenType.Number or JsonTokenType.True or JsonTokenType.False;
                            var selectedStatusToken = statusToken is JsonTokenType.None or JsonTokenType.Null
                                ? statusUpperToken
                                : statusToken;
                            var selectedStatusNonBlank = statusToken is JsonTokenType.None or JsonTokenType.Null
                                ? statusUpperNonBlank
                                : statusNonBlank;
                            var statusHasValue = selectedStatusToken is JsonTokenType.String
                                or JsonTokenType.Number or JsonTokenType.True or JsonTokenType.False;
                            if (!(processStatusHasValue ? selectedProcessStatusNonBlank : statusHasValue && selectedStatusNonBlank))
                            {
                                throw new OptimizerUnavailableException("optimizerTable", $"row {rowIndex} has no status");
                            }
                            rowIndex++;
                            rowActive = false;
                            pendingRowField = 0;
                            continue;
                        }
                        if (rowActive && reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 3)
                        {
                            pendingRowField = reader.ValueTextEquals("rank") ? rankField
                                : reader.ValueTextEquals("Rank") ? rankUpperField
                                : reader.ValueTextEquals("processStatus") ? processStatusField
                                : reader.ValueTextEquals("ProcessStatus") ? processStatusUpperField
                                : reader.ValueTextEquals("status") ? statusField
                                : reader.ValueTextEquals("Status") ? statusUpperField
                                : 0;
                            continue;
                        }
                        if (rowActive && pendingRowField != 0 && reader.CurrentDepth == 3)
                        {
                            var valueNonBlank = false;
                            if (pendingRowField is processStatusField or processStatusUpperField or statusField or statusUpperField)
                            {
                                valueNonBlank = reader.TokenType switch
                                {
                                    JsonTokenType.String => HasNonWhitespaceText(ref reader),
                                    JsonTokenType.Number or JsonTokenType.True or JsonTokenType.False => true,
                                    _ => false
                                };
                            }
                            switch (pendingRowField)
                            {
                                case rankField:
                                    rankToken = reader.TokenType;
                                    rankValid = reader.TokenType == JsonTokenType.Number
                                        && reader.TryGetInt32(out var rank)
                                        && rank >= 0;
                                    break;
                                case rankUpperField:
                                    rankUpperToken = reader.TokenType;
                                    rankUpperValid = reader.TokenType == JsonTokenType.Number
                                        && reader.TryGetInt32(out var rankUpper)
                                        && rankUpper >= 0;
                                    break;
                                case processStatusField:
                                    processStatusToken = reader.TokenType;
                                    processStatusNonBlank = valueNonBlank;
                                    break;
                                case processStatusUpperField:
                                    processStatusUpperToken = reader.TokenType;
                                    processStatusUpperNonBlank = valueNonBlank;
                                    break;
                                case statusField:
                                    statusToken = reader.TokenType;
                                    statusNonBlank = valueNonBlank;
                                    break;
                                case statusUpperField:
                                    statusUpperToken = reader.TokenType;
                                    statusUpperNonBlank = valueNonBlank;
                                    break;
                            }
                            pendingRowField = 0;
                            continue;
                        }
                        continue;
                    }
                    if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1)
                    {
                        pendingProperty = reader.GetString();
                        if (pendingProperty == "rows")
                        {
                            awaitingRowsArray = true;
                            continue;
                        }
                        continue;
                    }
                    if (reader.CurrentDepth != 1 || pendingProperty == null) continue;
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        var value = reader.GetString();
                        if (pendingProperty is "objective" or "Objective") objectiveName = value;
                        else if (pendingProperty is "objectiveUnit" or "ObjectiveUnit" or "unit" or "Unit") objectiveUnit = value;
                        pendingProperty = null;
                    }
                    else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray
                             or JsonTokenType.Number or JsonTokenType.True or JsonTokenType.False or JsonTokenType.Null)
                    {
                        pendingProperty = null;
                    }
                }
                var consumed = checked((int)reader.BytesConsumed);
                state = reader.CurrentState;
                var remaining = buffered + bytesRead - consumed;
                if (remaining > 0) Buffer.BlockCopy(buffer, consumed, buffer, 0, remaining);
                buffered = remaining;
                if (finalBlock) return new OptimizerTableHeader(objectiveName, objectiveUnit, hasRows, rowIndex);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        static bool HasNonWhitespaceText(ref Utf8JsonReader valueReader)
        {
            if (valueReader.ValueIsEscaped) return !string.IsNullOrWhiteSpace(valueReader.GetString());
            var value = valueReader.ValueSpan;
            while (!value.IsEmpty)
            {
                var status = System.Text.Rune.DecodeFromUtf8(value, out var rune, out var consumed);
                if (status != System.Buffers.OperationStatus.Done) return true;
                if (!System.Text.Rune.IsWhiteSpace(rune)) return true;
                value = value[consumed..];
            }
            return false;
        }
    }
    private sealed record ResolvedRun(string Id, string ConfiguredRun, string RunDirectory,
    string Grid, string ConfiguredGrid, string GridReason,
    string WalkForward, string ConfiguredWalkForward, string WalkForwardReason,
    IReadOnlyList<ResolvedTable> Tables);

    private ResolvedRun Resolve(string id, bool requireTable = true)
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
        var tables = FindTables(id, runDirectory, configuredRun);
        if (requireTable && tables.Count == 0)
        {
            throw new OptimizerUnavailableException("optimizerTable", NoArtifacts);
        }
        var grid = FindOptionalSidecar(runDirectory, configuredRun, "exported-grid.json", "optimizer grid");
        if (grid.Path == null && grid.Reason == null)
        {
            grid = FindOptionalSidecar(runDirectory, configuredRun, "parameter-export.json", "optimizer grid");
        }
        var walkForward = FindOptionalSidecar(runDirectory, configuredRun,
            "wl-walk-forward-summary.json", "walk-forward summary");
        return new ResolvedRun(
            id, configuredRun, runDirectory,
            grid.Path, grid.ConfiguredPath, grid.Reason,
            walkForward.Path, walkForward.ConfiguredPath, walkForward.Reason,
            tables);
    }

    private (string objectiveName, string objectiveUnit, string warning, bool? maximize, string[] gridNames, string reason) ReadGridInfo(ResolvedRun run)
    {
        if (run.GridReason != null)
        {
            return (null, null, null, null, Array.Empty<string>(), run.GridReason);
        }
        if (run.Grid == null)
        {
            return (null, null, null, null, Array.Empty<string>(), null);
        }
        try
        {
            string objectiveName = null;
            string objectiveUnit = null;
            string warning = null;
            bool? maximize = null;
            var gridNames = Array.Empty<string>();
            using var gridDocument = LoadJson(run.Grid, run.ConfiguredGrid, _options.MaxCandidateProbeBytes, "optimizer grid");
            var criterion = Property(gridDocument.RootElement, "optimization-criterion", "optimizationCriterion");
            if (criterion.ValueKind == JsonValueKind.Object)
            {
                objectiveName = StringOf(Property(criterion, "target", "Target"));
                var extremum = StringOf(Property(criterion, "extremum", "Extremum"));
                maximize = extremum?.ToLowerInvariant() switch
                {
                    "max" or "maximize" => true,
                    "min" or "minimize" => false,
                    _ => null
                };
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
            return (objectiveName, objectiveUnit, warning, maximize, gridNames, null);
        }
        catch (Exception exception) when (exception is OptimizerUnavailableException
                                          or ResultLimitException
                                          or UnauthorizedAccessException
                                          or JsonException
                                          or FormatException
                                          or ArgumentException
                                          or IOException)
        {
            var reason = SidecarFailureReason(exception, "Optimizer grid metadata");
            return (null, null, null, null, Array.Empty<string>(), reason);
        }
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

    private (IReadOnlyList<WalkForwardWindow> Windows, string Reason) ReadWindowsOrEmpty(ResolvedRun run)
    {
        if (run.WalkForwardReason != null)
        {
            return (Array.Empty<WalkForwardWindow>(), run.WalkForwardReason);
        }
        if (run.WalkForward == null)
        {
            return (Array.Empty<WalkForwardWindow>(), null);
        }
        try
        {
            return (ReadWindows(run.WalkForward, run.ConfiguredWalkForward), null);
        }
        catch (Exception exception) when (exception is OptimizerUnavailableException
                                          or ResultLimitException
                                          or UnauthorizedAccessException
                                          or JsonException
                                          or FormatException
                                          or ArgumentException
                                          or IOException)
        {
            var reason = SidecarFailureReason(exception, "Walk-forward summary metadata");
            return (Array.Empty<WalkForwardWindow>(), reason);
        }
    }

    private static string SidecarFailureReason(Exception exception, string description) => exception switch
    {
        OptimizerUnavailableException unavailable => unavailable.Reason,
        ResultLimitException limit => limit.Message,
        UnauthorizedAccessException => $"Access to {description} was denied.",
        IOException => $"{description} could not be read.",
        _ => exception.Message
    };

    public OptimizerDocument Import(string id)
    {
        var run = Resolve(id);
        var gridInfo = ReadGridInfo(run);
        var objectiveName = gridInfo.objectiveName;
        var objectiveUnit = gridInfo.objectiveUnit;
        var warning = gridInfo.warning;
        var attempts = new List<OptimizerAttempt>();
        foreach (var table in GetCachedTables(run))
        {
            var root = table.Root;
            ApplyTableMetadata(root, ref objectiveName, ref objectiveUnit, ref warning);
            var tableAttempts = ReadAttempts(root);
            if (tableAttempts.Count > _options.MaxRows - attempts.Count)
            {
                throw new ResultLimitException($"optimizer table exceeds the configured {_options.MaxRows} row limit.");
            }
            attempts.AddRange(tableAttempts.Select(attempt => attempt with { WindowIndex = table.Source.WindowIndex }));
        }
        var orderedAttempts = attempts
            .OrderBy(attempt => attempt.WindowIndex ?? int.MinValue)
            .ThenBy(attempt => attempt.DisplayOrder)
            .ToArray();
        var (windows, walkForwardReason) = ReadWindowsOrEmpty(run);
        var parameterNames = gridInfo.gridNames
            .Concat(orderedAttempts.SelectMany(attempt => attempt.Parameters.Keys))
            .Concat(windows.SelectMany(window => window.SelectedParameters.Keys))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        var ranked = orderedAttempts.Where(attempt => !attempt.IsFlagged).ToArray();
        var numericAxes = parameterNames.Where(name =>
            ranked.Length > 0 && ranked.All(attempt =>
                attempt.Parameters.TryGetValue(name, out var raw) && TryNumeric(raw, out _)))
            .ToArray();
        return new OptimizerDocument(
            id, "available", ProvisionalContract, objectiveName, objectiveUnit, warning,
            parameterNames, numericAxes, orderedAttempts, windows)
        {
            GridReason = gridInfo.reason,
            WalkForwardReason = walkForwardReason
        };
    }

    /// <summary>Metadata only: no attempt list is parsed or returned.</summary>
    public OptimizerMetadata ImportMetadata(string id)
    {
        var run = Resolve(id);
        var gridInfo = ReadGridInfo(run);
        var objectiveName = gridInfo.objectiveName;
        var objectiveUnit = gridInfo.objectiveUnit;
        var warning = gridInfo.warning;
        var maximize = gridInfo.maximize;
        bool? tableDirection = null;
        var tableDirectionSeen = false;
        var directionConflict = false;
        var candidateCount = 0;
        var names = new HashSet<string>(gridInfo.gridNames, StringComparer.Ordinal);
        var values = new Dictionary<string, Dictionary<string, decimal>>(StringComparer.Ordinal);
        var sortValues = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        HashSet<string> commonNumericAxes = null;
        foreach (var table in GetCachedTables(run))
        {
            var root = table.Root;
            var currentDirection = BoolOf(Property(root, "maximize", "Maximize"));
            if (currentDirection.HasValue)
            {
                if (!tableDirectionSeen)
                {
                    tableDirection = currentDirection;
                    tableDirectionSeen = true;
                }
                else if (tableDirection != currentDirection)
                {
                    directionConflict = true;
                }
            }
            ApplyTableMetadata(root, ref objectiveName, ref objectiveUnit, ref warning);
            var metadata = ReadMetadataRows(root, gridInfo.gridNames);
            if (metadata.count > _options.MaxRows - candidateCount)
            {
                throw new ResultLimitException($"optimizer table exceeds the configured {_options.MaxRows} row limit.");
            }
            candidateCount += metadata.count;
            if (metadata.usableCount > 0)
            {
                if (commonNumericAxes == null)
                {
                    commonNumericAxes = new HashSet<string>(metadata.axisValues.Keys, StringComparer.Ordinal);
                }
                else
                {
                    commonNumericAxes.IntersectWith(metadata.axisValues.Keys);
                }
            }
            names.UnionWith(metadata.parameterNames);
            foreach (var axis in metadata.axisValues)
            {
                if (!values.TryGetValue(axis.Key, out var axisValues))
                {
                    axisValues = new Dictionary<string, decimal>(StringComparer.Ordinal);
                    values.Add(axis.Key, axisValues);
                }
                foreach (var value in axis.Value) axisValues[value.Key] = value.Value;
            }
            foreach (var axis in metadata.axisSortValues)
            {
                if (!sortValues.TryGetValue(axis.Key, out var axisValues))
                {
                    axisValues = new Dictionary<string, string>(StringComparer.Ordinal);
                    sortValues.Add(axis.Key, axisValues);
                }
                foreach (var value in axis.Value) axisValues[value.Key] = value.Value;
            }
        }
        if (tableDirectionSeen) maximize = directionConflict ? null : tableDirection;
        var axisValuesResult = values
            .Where(pair => commonNumericAxes?.Contains(pair.Key) == true)
            .ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyDictionary<string, decimal>)pair.Value,
                StringComparer.Ordinal);
        var axisSortValuesResult = sortValues
            .Where(pair => commonNumericAxes?.Contains(pair.Key) == true)
            .ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyDictionary<string, string>)pair.Value,
                StringComparer.Ordinal);
        var (windows, walkForwardReason) = ReadWindowsOrEmpty(run);
        return new OptimizerMetadata(
            id, "available", ProvisionalContract, objectiveName, objectiveUnit, warning,
            names.OrderBy(name => name, StringComparer.Ordinal).ToArray(),
            axisValuesResult.Keys.OrderBy(key => key, StringComparer.Ordinal).ToArray(),
            axisValuesResult, axisSortValuesResult, candidateCount, windows)
        {
            GridReason = gridInfo.reason,
            WalkForwardReason = walkForwardReason,
            Maximize = maximize
        };
    }

    /// <summary>Parses only the requested page; the full attempt list is never materialized.</summary>
    public OptimizerPage ImportPage(string id, int offset, int limit)
    {
        var run = Resolve(id);
        var start = Math.Max(0, offset);
        var count = Math.Clamp(limit, 1, Math.Max(1, _options.MaxRows));
        var end = (long)start + count;
        var total = 0;
        var page = new List<OptimizerAttempt>();
        foreach (var table in GetCachedTables(run))
        {
            var root = table.Root;
            if (!root.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array)
            {
                throw new OptimizerUnavailableException("optimizerTable", "optimizer table has no rows array");
            }
            if (rows.GetArrayLength() > _options.MaxRows - total)
            {
                throw new ResultLimitException($"optimizer table exceeds the configured {_options.MaxRows} row limit.");
            }
            var index = 0;
            foreach (var row in rows.EnumerateArray())
            {
                var absoluteIndex = total + index;
                ValidateRowShape(row, absoluteIndex);
                if (absoluteIndex >= start && absoluteIndex < end)
                {
                    page.Add(ReadAttempt(row, absoluteIndex) with { WindowIndex = table.Source.WindowIndex });
                }
                index++;
            }
            total += index;
        }
        return new OptimizerPage(page, total, Math.Clamp(offset, 0, total), count);
    }

    private (int count, int usableCount, IReadOnlyDictionary<string, IReadOnlyDictionary<string, decimal>> axisValues, IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> axisSortValues, string[] parameterNames) ReadMetadataRows(JsonElement root, string[] gridNames)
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
        var index = 0;
        foreach (var row in rows.EnumerateArray())
        {
            ValidateRowShape(row, index++);
            var parameters = Property(row, "parameters", "Parameters");
            if (parameters.ValueKind != JsonValueKind.Object) continue;
            foreach (var parameter in parameters.EnumerateObject()) names.Add(parameter.Name);
        }

        var values = new Dictionary<string, Dictionary<string, decimal>>(StringComparer.Ordinal);
        var sortValues = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        var invalidAxes = new HashSet<string>(StringComparer.Ordinal);
        var usableCount = 0;
        foreach (var row in rows.EnumerateArray())
        {
            if (!IsUsableRow(row)) continue;
            usableCount++;
            var parameters = Property(row, "parameters", "Parameters");
            foreach (var name in names)
            {
                if (invalidAxes.Contains(name)) continue;
                var raw = parameters.TryGetProperty(name, out var parameter)
                    ? StringOf(parameter) ?? parameter.GetRawText()
                    : null;
                if (raw == null || !TryNumeric(raw, out var numeric))
                {
                    invalidAxes.Add(name);
                    values.Remove(name);
                    sortValues.Remove(name);
                    continue;
                }
                if (!values.TryGetValue(name, out var byValue))
                {
                    byValue = new Dictionary<string, decimal>(StringComparer.Ordinal);
                    values.Add(name, byValue);
                }
                byValue[raw] = numeric;
                if (!sortValues.TryGetValue(name, out var bySortValue))
                {
                    bySortValue = new Dictionary<string, string>(StringComparer.Ordinal);
                    sortValues.Add(name, bySortValue);
                }
                bySortValue[raw] = numeric.ToString(CultureInfo.InvariantCulture);
            }
        }
        var axisValues = values.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyDictionary<string, decimal>)pair.Value,
            StringComparer.Ordinal);
        var axisSortValues = sortValues.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyDictionary<string, string>)pair.Value,
            StringComparer.Ordinal);
        return (total, usableCount, axisValues, axisSortValues, names.OrderBy(name => name, StringComparer.Ordinal).ToArray());
    }
    private static ResolvedTable SnapshotTable(int? windowIndex, string path, string configuredPath)
    {
        var file = new FileInfo(path);
        file.Refresh();
        return new ResolvedTable(windowIndex, path, configuredPath, file.LastWriteTimeUtc, file.Length);
    }

    private IReadOnlyList<ResolvedTable> FindTables(string id, string runDirectory, string configuredRun)
    {
        var tables = new List<ResolvedTable>();
        foreach (var directory in ResultFileAccess.EnumerateDirectories(runDirectory))
        {
            var configuredDirectory = Path.Combine(configuredRun, Path.GetRelativePath(runDirectory, directory));
            if (ResultFileAccess.IsLink(directory) || ResultFileAccess.IsLink(configuredDirectory))
            {
                continue;
            }
            var folder = Path.GetFileName(directory);
            var prefix = folder.StartsWith("wl-window-", StringComparison.Ordinal) ? "wl-window-"
                : folder.StartsWith("window-", StringComparison.Ordinal) ? "window-"
                : null;
            if (prefix == null || !int.TryParse(folder[prefix.Length..], NumberStyles.None,
                    CultureInfo.InvariantCulture, out var index))
            {
                continue;
            }
            var candidate = ResultFileAccess.EnumerateFiles(directory, "wl-optimization-table.json").FirstOrDefault()
                            ?? ResultFileAccess.EnumerateFiles(directory, "optimization-table.json").FirstOrDefault();
            if (candidate == null)
            {
                continue;
            }
            var configuredCandidate = Path.Combine(configuredDirectory, Path.GetRelativePath(directory, candidate));
            if (ResultFileAccess.IsLink(candidate) || ResultFileAccess.IsLink(configuredCandidate))
            {
                continue;
            }
            tables.Add(SnapshotTable(index, candidate, configuredCandidate));
        }

        if (tables.Count == 0)
        {
            var named = FindOptional(id, runDirectory, configuredRun, "wl-optimization-table.json")
                        ?? FindOptional(id, runDirectory, configuredRun, "optimization-table.json");
            if (named != null)
            {
                tables.Add(SnapshotTable(null, named,
                    Path.Combine(configuredRun, Path.GetRelativePath(runDirectory, named))));
            }
        }
        return tables.OrderBy(table => table.WindowIndex).ThenBy(table => table.Path, StringComparer.Ordinal).ToArray();
    }

    private (string Path, string ConfiguredPath, string Reason) FindOptionalSidecar(
        string runDirectory, string configuredRun, string fileName, string description)
    {
        try
        {
            var path = Directory.EnumerateFiles(runDirectory, fileName, SearchOption.TopDirectoryOnly)
                .OrderBy(candidate => candidate, StringComparer.Ordinal)
                .FirstOrDefault();
            if (path == null) return (null, null, null);

            var configuredPath = Path.Combine(configuredRun, Path.GetRelativePath(runDirectory, path));
            if (ResultFileAccess.IsLink(path) || ResultFileAccess.IsLink(configuredPath))
            {
                return (null, null, $"A symlinked {description} artifact is not importable.");
            }
            return (path, configuredPath, null);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            return (null, null, SidecarFailureReason(exception, description));
        }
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

    private readonly record struct RowClassification(string Status, bool Failed, bool Infeasible,
        bool OutOfSample, decimal? Objective, bool MalformedParameters, bool UnknownStatus)
    {
        public bool IsUsable => !Failed && !Infeasible && !OutOfSample && Objective != null
                                && !MalformedParameters && !UnknownStatus;
    }

    private static RowClassification ClassifyRow(JsonElement row)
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
        var parameters = Property(row, "parameters", "Parameters");
        return new RowClassification(status, failed, infeasible, outOfSample, objective,
            parameters.ValueKind != JsonValueKind.Object, !KnownStatuses.Contains(status));
    }

    private static bool IsUsableRow(JsonElement row) => ClassifyRow(row).IsUsable;
    private OptimizerAttempt ReadAttempt(JsonElement row, int ordinal)
    {
        ValidateRowShape(row, ordinal);
        AttemptsMaterialized++;
        var rank = Property(row, "rank", "Rank").GetInt32();
        var classification = ClassifyRow(row);
        var parametersElement = Property(row, "parameters", "Parameters");
        var parameters = ReadStringMap(parametersElement);

        var reasons = new List<string>();
        if (classification.Objective == null) reasons.Add("objective not recorded by source");
        if (classification.MalformedParameters) reasons.Add("parameter map missing or malformed");
        if (classification.UnknownStatus) reasons.Add($"unrecognized status: {classification.Status}");
        var nonRanking = reasons.Count > 0;
        var reason = nonRanking ? string.Join("; ", reasons) : null;
        var order = classification.OutOfSample ? OutOfSampleOrderBase
            : classification.Failed || classification.Infeasible || nonRanking ? FailedOrderBase
            : 0L;
        return new OptimizerAttempt(
            rank,
            classification.Status,
            ParametersText(parameters),
            parameters,
            classification.Objective,
            ReadStringMap(Property(row, "metrics", "Metrics")),
            classification.Failed,
            classification.Infeasible,
            classification.OutOfSample,
            nonRanking,
            reason,
            order + ordinal,
            RunId: StringOf(Property(row, "runId", "RunId")));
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
                DecimalOf(Property(item, "efficiencyRatio", "EfficiencyRatio")))
            {
                NativeSelectionWarning = StringOf(Property(item, "nativeSelectionWarning", "NativeSelectionWarning"))
            });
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
