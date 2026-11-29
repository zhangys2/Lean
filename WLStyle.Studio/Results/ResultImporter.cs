using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.Security;
using Contract = WLStyle.Studio.Contracts;

namespace QuantConnect.WLStyle.Studio.ResultImport;

/// <summary>Raised when a result folder cannot be normalized. Never contains a request-supplied absolute path.</summary>
public class ResultImportException : Exception
{
    public ResultImportException(string message, Exception inner = null) : base(message, inner)
    {
    }
}

/// <summary>One required artifact row field is missing, unparsable, or out of range.</summary>
internal sealed class ArtifactRowException : Exception
{
    public ArtifactRowException(int row, string field, Exception inner = null)
        : base($"row {row} field {field}", inner)
    {
        Row = row;
        Field = field;
    }

    public int Row { get; }
    public string Field { get; }
}

/// <summary>One row of GET /api/results.</summary>
public sealed record ResultListEntry(
    string Id,
    string Label,
    string Status,
    DateTimeOffset? StartedUtc,
    DateTimeOffset? CompletedUtc,
    string ScoreCardAvailability);

/// <summary>
/// Read-only normalizer for a completed Lean output folder beneath the configured results root.
/// Every file is opened before its real path is checked; no source file is ever written.
/// </summary>
public sealed class ResultImporter
{
    public const string NotRecorded = "not recorded by source";
    public const string NotAttributable = "object-store artifact not attributable to this run";
    public const string NotPersisted = "object-store artifact not persisted";
    public const string ProvisionalOptimizer = "provisional-pr-9";

    private static readonly HashSet<string> DocumentedWlKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "WL_NetProfit", "WL_NetProfitPct", "WL_APR", "WL_MaxDrawdown", "WL_MaxDrawdownPct",
        "WL_MaxDrawdownMagnitudePct", "WL_RecoveryFactor", "WL_ProfitFactor", "WL_GrossProfit",
        "WL_GrossLoss", "WL_SharpeRatio", "WL_SortinoRatio", "WL_WinRatePct", "WL_AvgProfitPct",
        "WL_AvgBarsHeld", "WL_ExposurePct", "WL_TradeCount", "WL_WinningTradeCount",
        "WL_LosingTradeCount", "WL_BreakEvenTradeCount", "WL_NsfCount"
    };

    private readonly RootedPathResolver _resolver;
    private readonly string _resultsRoot;
    private readonly ResultImportOptions _options;

    public ResultImporter(StudioRootPaths roots, RootedPathResolver resolver)
        : this(roots, resolver, new ResultImportOptions())
    {
    }

    public ResultImporter(StudioRootPaths roots, RootedPathResolver resolver, IConfiguration configuration)
        : this(roots, resolver, ResultImportOptions.From(configuration))
    {
    }

    internal ResultImporter(StudioRootPaths roots, RootedPathResolver resolver, ResultImportOptions options)
    {
        ArgumentNullException.ThrowIfNull(roots);
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _resultsRoot = Path.GetFullPath(roots.Results);
        _options = options ?? new ResultImportOptions();
    }

    /// <summary>Lists result-folder ids. Unparseable folders are listed with status "unavailable".</summary>
    public IReadOnlyList<ResultListEntry> List()
    {
        var root = _resolver.Resolve(StudioRootPaths.NameOfResults, ".");
        var entries = new List<ResultListEntry>();
        foreach (var directory in ResultFileAccess.EnumerateDirectories(root))
        {
            var id = Path.GetFileName(directory);
            if (string.IsNullOrEmpty(id) || id.StartsWith(".", StringComparison.Ordinal))
            {
                continue;
            }
            if (!TryImport(id, out var document))
            {
                entries.Add(new ResultListEntry(id, id, "unavailable", null, null, "unavailable"));
                continue;
            }
            entries.Add(new ResultListEntry(
                id,
                $"{id} · {document.Strategy.Name}",
                document.Run.Status,
                document.Run.StartedUtc,
                document.Run.CompletedUtc,
                document.ScoreCard.Availability));
        }
        return entries;
    }

    public bool TryImport(string id, out Contract.StudioResultDocument document)
    {
        try
        {
            document = Import(id);
            return true;
        }
        catch (Exception exception) when (exception is ResultImportException
                                          or JsonException
                                          or FormatException
                                          or UnauthorizedAccessException
                                          or ArgumentException
                                          or IOException)
        {
            document = null;
            return false;
        }
    }

    public Contract.StudioResultDocument Import(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("A result id is required.", nameof(id));
        }
        if (id.Contains('/') || id.Contains('\\') || id.Contains("..", StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("A result id must be a single folder name beneath the results root.");
        }

        // Resolve through A1's resolver; this rejects traversal, absolute paths and symlink escapes.
        var runDirectory = _resolver.Resolve(StudioRootPaths.NameOfResults, id);
        if (ResultFileAccess.IsLink(runDirectory))
        {
            throw new UnauthorizedAccessException("A symlinked result folder is not an importable run.");
        }
        if (!Directory.Exists(runDirectory))
        {
            throw new ResultNotFoundException($"Result folder '{id}' does not exist.");
        }

        // Enumeration skips symlinked entries, but an explicitly named result artifact must be
        // rejected rather than silently ignored in favour of another file.
        foreach (var name in new[] { "result.json", "summary.json" })
        {
            var named = Path.Combine(runDirectory, name);
            if (File.Exists(named) && ResultFileAccess.IsLink(named))
            {
                throw new UnauthorizedAccessException("A symlinked result artifact is not importable.");
            }
        }

        var files = ResultFileAccess.EnumerateFiles(runDirectory, "*.json").ToArray();
        var summaryPath = FindSummaryPath(files);
        var resultPath = FindResultPath(id, files, summaryPath);
        if (summaryPath == null && resultPath == null)
        {
            throw new ResultImportException($"Result folder '{id}' has no Lean result JSON.");
        }

        using var summary = summaryPath == null
            ? null
            : LoadJson(id, summaryPath, _options.MaxResultJsonBytes, "result JSON");
        using var result = resultPath == null
            ? null
            : LoadJson(id, resultPath, _options.MaxResultJsonBytes, "result JSON");
        var primary = summary != null ? summary.RootElement : result.RootElement;

        var state = GetObject(primary, "state");
        var configuration = GetObject(primary, "algorithmConfiguration");
        var statistics = GetObject(primary, "statistics");
        var runtime = GetObject(primary, "runtimeStatistics");

        var run = new Contract.RunIdentity(
            id,
            ParseTimestamp(GetProperty(state, "StartTime")),
            ParseTimestamp(GetProperty(state, "EndTime")),
            GetString(GetProperty(state, "Status")) ?? string.Empty);

        var parameters = ReadStringMap(GetObject(configuration, "parameters"));
        var strategy = new Contract.StrategyIdentity(
            GetString(GetProperty(state, "Name")) ?? GetString(GetProperty(configuration, "Name")),
            new Contract.SourceValue<string>(null, NotRecorded),
            new Contract.SourceValue<string>(null, NotRecorded),
            parameters);

        var symbols = DeriveSymbols(id, runDirectory, result);
        var configurationDoc = new Contract.BacktestConfiguration(
            new Contract.SourceValue<string>(null, NotRecorded),
            symbols.Count == 0
                ? new Contract.SourceValue<IReadOnlyList<string>>(null, NotRecorded)
                : new Contract.SourceValue<IReadOnlyList<string>>(
                    symbols, "derived from result events/trades; not the configured universe"),
            new Contract.SourceValue<string>(null, NotRecorded),
            ParseTimestamp(GetProperty(configuration, "StartDate")),
            ParseTimestamp(GetProperty(configuration, "EndDate")),
            new Contract.SourceValue<string>(GetString(GetProperty(statistics, "Start Equity")), null),
            GetString(GetProperty(configuration, "AccountCurrency")) ?? string.Empty,
            new Contract.SourceValue<decimal>(default, NotRecorded));

        var leanStatistics = ReadLeanStatistics(statistics);
        var wl = ReadWlStatistics(statistics, runtime, out var additionalStatistics);
        var scoreCard = ReadScoreCard(id, runDirectory, statistics, runtime, out var scoreCardArtifacts);
        var artifacts = BuildArtifacts(id, runDirectory, summaryPath, resultPath, scoreCardArtifacts);

        return new Contract.StudioResultDocument(
            1,
            run,
            strategy,
            configurationDoc,
            artifacts,
            leanStatistics,
            wl,
            additionalStatistics,
            scoreCard,
            new Contract.ReturnSeriesSection("unavailable", "percent", Array.Empty<Contract.ReturnPoint>()),
            new Contract.ReturnSeriesSection("unavailable", "percent", Array.Empty<Contract.ReturnPoint>()),
            new Contract.OptimizerSection(
                "unavailable", ProvisionalOptimizer, null, null,
                Array.Empty<Contract.OptimizerCandidate>(), Array.Empty<Contract.WalkForwardWindow>()),
            new Contract.ChartSection(
                "unavailable", "No per-symbol price-bar artifact is present in this result.",
                Array.Empty<Contract.PriceBar>()));
    }

    private static string FindSummaryPath(string[] files)
    {
        var named = files.FirstOrDefault(path =>
            Path.GetFileName(path).Equals("summary.json", StringComparison.OrdinalIgnoreCase));
        return named ?? files.FirstOrDefault(path =>
            path.EndsWith("-summary.json", StringComparison.OrdinalIgnoreCase));
    }

    private string FindResultPath(string id, string[] files, string summaryPath)
    {
        var named = files.FirstOrDefault(path =>
            Path.GetFileName(path).Equals("result.json", StringComparison.OrdinalIgnoreCase));
        if (named != null)
        {
            return named;
        }
        if (summaryPath != null)
        {
            var name = Path.GetFileName(summaryPath);
            var baseName = name.EndsWith("-summary.json", StringComparison.OrdinalIgnoreCase)
                ? name[..^"-summary.json".Length]
                : null;
            if (baseName != null)
            {
                var expected = _resolver.Resolve(StudioRootPaths.NameOfResults, $"{id}/{baseName}.json");
                if (File.Exists(expected) && !ResultFileAccess.IsLink(expected))
                {
                    return expected;
                }
            }
        }
        // Fixture folders may contain parameter metadata alongside the result; pick the JSON
        // that actually looks like a Lean result rather than the first file by name. Oversized
        // or deeply nested candidates are skipped rather than read into memory.
        return files.FirstOrDefault(path =>
        {
            var name = Path.GetFileName(path);
            if (name.Equals("summary.json", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("-summary.json", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("-order-events.json", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("wl-", StringComparison.OrdinalIgnoreCase)
                || name.Equals("exported-grid.json", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("data-monitor-report-", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            try
            {
                using var candidate = LoadJson(
                    id, path, _options.MaxCandidateProbeBytes, "candidate probe");
                return GetProperty(candidate.RootElement, "State").ValueKind == JsonValueKind.Object
                       || GetProperty(candidate.RootElement, "statistics").ValueKind == JsonValueKind.Object
                       || GetProperty(candidate.RootElement, "Statistics").ValueKind == JsonValueKind.Object;
            }
            catch (ResultImportException)
            {
                return false;
            }
        });
    }

    private JsonDocument LoadJson(string id, string path, long byteLimit, string label)
    {
        try
        {
            using var stream = ResultFileAccess.OpenRead(path, _resultsRoot);
            if (stream.Length > byteLimit)
            {
                throw new ResultLimitException(
                    $"{label} exceeds the {byteLimit} byte limit for result '{id}'.");
            }

            return JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = _options.MaxJsonDepth });
        }
        catch (JsonException exception) when (exception.Message.Contains("depth", StringComparison.OrdinalIgnoreCase)
                                               || exception.Message.Contains("exceed", StringComparison.OrdinalIgnoreCase)
                                               || exception.Message.Contains("maximum", StringComparison.OrdinalIgnoreCase))
        {
            throw new ResultImportException(
                $"{label} exceeds the JSON depth limit of {_options.MaxJsonDepth} for result '{id}'.", exception);
        }
        catch (JsonException exception)
        {
            throw new ResultImportException(
                $"Malformed JSON in result '{id}' artifact '{Path.GetFileName(path)}'.", exception);
        }
    }

    private IReadOnlyList<string> DeriveSymbols(string id, string runDirectory, JsonDocument result)
    {
        var symbols = new HashSet<string>(StringComparer.Ordinal);
        var orderEventsPath = ResultFileAccess.EnumerateFiles(runDirectory, "*-order-events.json").FirstOrDefault();
        if (orderEventsPath != null)
        {
            using var document = LoadJson(id, orderEventsPath, _options.MaxResultJsonBytes, "order-events JSON");
            if (document.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in document.RootElement.EnumerateArray())
                {
                    var value = GetString(GetProperty(item, "symbolValue"));
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        symbols.Add(value);
                    }
                }
            }
        }
        if (symbols.Count == 0 && result != null)
        {
            var closedTrades = GetProperty(
                GetProperty(result.RootElement, "TotalPerformance"), "ClosedTrades");
            if (closedTrades.ValueKind == JsonValueKind.Array)
            {
                foreach (var trade in closedTrades.EnumerateArray())
                {
                    var tradeSymbols = GetProperty(trade, "Symbols");
                    if (tradeSymbols.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }
                    foreach (var symbol in tradeSymbols.EnumerateArray())
                    {
                        var value = GetString(GetProperty(symbol, "value"));
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            symbols.Add(value);
                        }
                    }
                }
            }
        }
        return symbols.OrderBy(symbol => symbol, StringComparer.Ordinal).ToArray();
    }

    private Contract.MetricSection ReadLeanStatistics(JsonElement statistics)
    {
        var values = new Dictionary<string, Contract.LeanMetricValue>(StringComparer.Ordinal);
        if (statistics.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in statistics.EnumerateObject())
            {
                var raw = RawText(property.Value);
                decimal? parsed = null;
                string unit = null;
                var text = raw?.Trim() ?? string.Empty;
                if (text.EndsWith('%'))
                {
                    if (decimal.TryParse(text[..^1].Trim(), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                            CultureInfo.InvariantCulture, out var percent))
                    {
                        parsed = percent;
                        unit = "percent";
                    }
                }
                else if (text.StartsWith('$'))
                {
                    var number = text[1..].Replace(",", string.Empty, StringComparison.Ordinal).Trim();
                    if (decimal.TryParse(number, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                            CultureInfo.InvariantCulture, out var money))
                    {
                        parsed = money;
                        unit = "currency";
                    }
                }
                values[property.Name] = new Contract.LeanMetricValue(raw, parsed, unit);
            }
        }

        var metrics = new VerbatimMetricDictionary<Contract.LeanMetricValue>(values);
        return new Contract.MetricSection(
            metrics.Count == 0 ? "unavailable" : "available", metrics);
    }

    private static Contract.RawMetricSection ReadWlStatistics(
        JsonElement statistics, JsonElement runtimeStatistics,
        out IReadOnlyDictionary<string, string> additionalStatistics)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var extras = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var source in new[] { statistics, runtimeStatistics })
        {
            if (source.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            foreach (var property in source.EnumerateObject())
            {
                if (!property.Name.StartsWith("WL_", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (DocumentedWlKeys.Contains(property.Name))
                {
                    values[property.Name] = RawText(property.Value) ?? string.Empty;
                }
                else
                {
                    // Rule 1: pass undocumented WL_* keys through unchanged; never drop a source key.
                    extras[property.Name] = RawText(property.Value) ?? string.Empty;
                }
            }
        }
        additionalStatistics = new VerbatimMetricDictionary<string>(extras);
        var metrics = new VerbatimMetricDictionary<string>(values);
        return new Contract.RawMetricSection(metrics.Count == 0 ? "unavailable" : "available", metrics);
    }

    private Contract.ScoreCardSection ReadScoreCard(
        string id, string runDirectory, JsonElement statistics, JsonElement runtime,
        out IReadOnlyList<Contract.ArtifactReference> artifacts)
    {
        var artifactList = new List<Contract.ArtifactReference>();
        var storage = _resolver.Resolve(StudioRootPaths.NameOfResults, $"{id}/storage/wl-scorecard");
        var hasRunStorage = Directory.Exists(_resolver.Resolve(StudioRootPaths.NameOfResults, $"{id}/storage"))
                            && !ResultFileAccess.IsLink(_resolver.Resolve(StudioRootPaths.NameOfResults, $"{id}/storage"));
        var missingReason = hasRunStorage ? NotPersisted : NotAttributable;

        var curve = ReadArtifact<Contract.EquityPoint>(
            id, storage, "equity-drawdown.json", "scorecard-equity-drawdown", missingReason,
            ParseEquityPoint, artifactList);
        var trades = ReadArtifact<Contract.ClosedTrade>(
            id, storage, "closed-trades.json", "scorecard-closed-trades", missingReason,
            ParseClosedTrade, artifactList);
        var nsf = ReadArtifact<Contract.NsfPosition>(
            id, storage, "nsf-positions.json", "scorecard-nsf-positions", missingReason,
            ParseNsfPosition, artifactList);

        var any = curve.Availability == "available" || trades.Availability == "available"
                  || nsf.Availability == "available";
        decimal? GetWl(string key) => any ? ParseDecimal(RawText(GetProperty(statistics, key))) : null;

        var section = new Contract.ScoreCardSection(
            any ? "available" : "unavailable",
            any ? null : missingReason,
            any ? ParseDecimal(RawText(GetProperty(statistics, "Start Equity"))) : null,
            any ? ParseDecimal(RawText(GetProperty(statistics, "End Equity"))) : null,
            GetWl("WL_NetProfit"),
            GetWl("WL_NetProfitPct"),
            GetWl("WL_APR"),
            GetWl("WL_MaxDrawdown"),
            GetWl("WL_MaxDrawdownPct"),
            GetWl("WL_MaxDrawdownMagnitudePct"),
            GetWl("WL_RecoveryFactor"),
            GetWl("WL_ProfitFactor"),
            GetWl("WL_GrossProfit"),
            GetWl("WL_GrossLoss"),
            GetWl("WL_SharpeRatio"),
            GetWl("WL_SortinoRatio"),
            GetWl("WL_WinRatePct"),
            GetWl("WL_AvgProfitPct"),
            GetWl("WL_AvgBarsHeld"),
            GetWl("WL_ExposurePct"),
            any ? ParseInt(GetWl("WL_TradeCount")) : null,
            any ? ParseInt(GetWl("WL_WinningTradeCount")) : null,
            any ? ParseInt(GetWl("WL_LosingTradeCount")) : null,
            any ? ParseInt(GetWl("WL_BreakEvenTradeCount")) : null,
            any ? ParseInt(GetWl("WL_NsfCount")) : null,
            curve, trades, nsf);

        artifacts = artifactList;
        return section;
    }

    private Contract.ArtifactSection<IReadOnlyList<T>> ReadArtifact<T>(
        string id, string storageDirectory, string fileName, string kind, string missingReason,
        Func<JsonElement, int, T> parse, List<Contract.ArtifactReference> artifacts)
    {
        var key = "wl-scorecard/" + fileName;
        var physical = _resolver.Resolve(StudioRootPaths.NameOfResults,
            $"{id}/storage/wl-scorecard/{fileName}");
        if (!File.Exists(physical) || ResultFileAccess.IsLink(physical))
        {
            artifacts.Add(new Contract.ArtifactReference(
                kind, key, "object-store-key", "unavailable", missingReason, "application/json"));
            return new Contract.ArtifactSection<IReadOnlyList<T>>("unavailable", missingReason, null);
        }

        try
        {
            using var document = LoadJson(id, physical, _options.MaxArtifactBytes, "scorecard artifact");
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new ArtifactRowException(-1, "root");
            }

            var rows = new List<T>();
            var index = 0;
            foreach (var row in document.RootElement.EnumerateArray())
            {
                if (index >= _options.MaxRows)
                {
                    throw new ResultLimitException(
                        $"scorecard artifact '{fileName}' exceeds the {_options.MaxRows} row limit for result '{id}'.");
                }
                rows.Add(parse(row, index));
                index++;
            }

            artifacts.Add(new Contract.ArtifactReference(
                kind, $"storage/wl-scorecard/{fileName}", "result-relative", "available", null, "application/json"));
            return new Contract.ArtifactSection<IReadOnlyList<T>>("available", null, rows);
        }
        catch (Exception exception) when (exception is ArtifactRowException or ResultImportException or JsonException)
        {
            var reason = exception switch
            {
                ArtifactRowException row => $"malformed artifact: {fileName} row {row.Row} field {row.Field}",
                _ => exception.Message
            };
            artifacts.Add(new Contract.ArtifactReference(
                kind, key, "object-store-key", "unavailable", reason, "application/json"));
            return new Contract.ArtifactSection<IReadOnlyList<T>>("unavailable", reason, null);
        }
    }

    private IReadOnlyList<Contract.ArtifactReference> BuildArtifacts(
        string id, string runDirectory, string summaryPath, string resultPath,
        IReadOnlyList<Contract.ArtifactReference> scoreCardArtifacts)
    {
        var artifacts = new List<Contract.ArtifactReference>(scoreCardArtifacts);
        foreach (var (kind, path, mediaType) in CandidateArtifacts(id, summaryPath, resultPath, runDirectory))
        {
            if (path != null)
            {
                artifacts.Add(new Contract.ArtifactReference(
                    kind, Path.GetRelativePath(runDirectory, path).Replace('\\', '/'),
                    "result-relative", "available", null, mediaType));
            }
        }
        // Named unavailable sections for optional artifacts whose producing ticket is not done.
        artifacts.Add(new Contract.ArtifactReference(
            "optimizer-table", "wl-optimization-table.json", "object-store-key", "unavailable",
            "PR #9 optimizer table is not a stable import contract", "application/json"));
        artifacts.Add(new Contract.ArtifactReference(
            "walk-forward-summary", "wl-walk-forward-summary.json", "object-store-key", "unavailable",
            "PR #9 walk-forward output is not a stable import contract", "application/json"));
        artifacts.Add(new Contract.ArtifactReference(
            "price-bars", "per-symbol-chart", "unavailable", "unavailable",
            "P5-F per-symbol chart artifact is not emitted", null));
        artifacts.Add(new Contract.ArtifactReference(
            "monthly-returns", "monthly-returns", "unavailable", "unavailable",
            "WLBacktestReport does not expose a monthly return series", null));
        artifacts.Add(new Contract.ArtifactReference(
            "annual-returns", "annual-returns", "unavailable", "unavailable",
            "WLBacktestReport does not expose an annual return series", null));
        return artifacts;
    }

    private IEnumerable<(string Kind, string Path, string MediaType)> CandidateArtifacts(
        string id, string summaryPath, string resultPath, string runDirectory)
    {
        if (summaryPath != null && File.Exists(summaryPath))
        {
            yield return ("result-summary", summaryPath, "application/json");
        }
        if (resultPath != null && File.Exists(resultPath))
        {
            yield return ("result-json", resultPath, "application/json");
        }
        foreach (var path in ResultFileAccess.EnumerateFiles(runDirectory, "*-order-events.json"))
        {
            yield return ("order-events", path, "application/json");
        }
        foreach (var path in ResultFileAccess.EnumerateFiles(runDirectory, "log.txt"))
        {
            yield return ("log", path, "text/plain");
        }
    }

    private static Contract.EquityPoint ParseEquityPoint(JsonElement row, int index) => new(
        ParseRequiredUtc(row, "TimeUtc", index),
        ParseRequiredDecimal(row, "Equity", index),
        ParseRequiredDecimal(row, "Drawdown", index),
        ParseOptionalDecimal(row, "DrawdownPercent"));

    private static Contract.ClosedTrade ParseClosedTrade(JsonElement row, int index) => new(
        ParseRequiredString(row, "Symbol", index),
        ParseRequiredUtc(row, "EntryTimeUtc", index),
        ParseRequiredUtc(row, "ExitTimeUtc", index),
        ParseRequiredDecimal(row, "Quantity", index),
        ParseRequiredDecimal(row, "EntryPrice", index),
        ParseRequiredDecimal(row, "ExitPrice", index),
        ParseRequiredDecimal(row, "Fees", index),
        ParseRequiredDecimal(row, "EntryBasis", index),
        ParseRequiredDecimal(row, "NetProfit", index),
        ParseRequiredInt(row, "BarsHeld", index),
        ParseOptionalDecimal(row, "ReturnPercent"),
        ReadDirection(row));

    /// <summary>
    /// Direction is optional in the object-store export. Preserve it verbatim when present;
    /// never infer a side from price, quantity, or order records.
    /// </summary>
    private static Contract.SourceValue<string> ReadDirection(JsonElement row)
    {
        var value = GetString(GetProperty(row, "Direction"));
        return string.IsNullOrWhiteSpace(value)
            ? new Contract.SourceValue<string>(null, NotRecorded)
            : new Contract.SourceValue<string>(value, null);
    }

    private static Contract.NsfPosition ParseNsfPosition(JsonElement row, int index) => new(
        ParseRequiredString(row, "Symbol", index),
        ParseRequiredUtc(row, "SignalTimeUtc", index),
        ParseRequiredString(row, "Reason", index),
        ParseRequiredDecimal(row, "Quantity", index));

    private static JsonElement Required(JsonElement row, string field, int index)
    {
        var value = GetProperty(row, field);
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            throw new ArtifactRowException(index, field);
        }
        return value;
    }

    private static string ParseRequiredString(JsonElement row, string field, int index)
    {
        var value = GetString(Required(row, field, index));
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArtifactRowException(index, field);
        }
        return value;
    }

    private static decimal ParseRequiredDecimal(JsonElement row, string field, int index)
    {
        return ParseDecimal(RawText(Required(row, field, index)))
               ?? throw new ArtifactRowException(index, field);
    }

    private static decimal? ParseOptionalDecimal(JsonElement row, string field)
    {
        var value = GetProperty(row, field);
        return value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? null
            : ParseDecimal(RawText(value));
    }

    private static int ParseRequiredInt(JsonElement row, string field, int index)
    {
        var value = ParseDecimal(RawText(Required(row, field, index)));
        if (!value.HasValue || value.Value != decimal.Truncate(value.Value)
                            || value.Value < int.MinValue || value.Value > int.MaxValue)
        {
            throw new ArtifactRowException(index, field);
        }
        return (int)value.Value;
    }

    private static DateTime ParseRequiredUtc(JsonElement row, string field, int index)
    {
        return ParseTimestamp(Required(row, field, index))?.UtcDateTime
               ?? throw new ArtifactRowException(index, field);
    }

    private static DateTimeOffset? ParseTimestamp(JsonElement element)
    {
        var text = GetString(element);
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeUniversal, out var value) ? value : null;
    }

    private static decimal? ParseDecimal(string text)
    {
        return decimal.TryParse(text?.Replace(",", string.Empty, StringComparison.Ordinal),
            NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign | NumberStyles.AllowExponent,
            CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static int? ParseInt(decimal? value) => value.HasValue ? (int)value.Value : null;

    private static string RawText(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
        _ => element.GetRawText()
    };

    private static string GetString(JsonElement element) =>
        element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private static IReadOnlyDictionary<string, string> ReadStringMap(JsonElement element)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                result[property.Name] = RawText(property.Value) ?? string.Empty;
            }
        }
        return new VerbatimMetricDictionary<string>(result);
    }

    private static JsonElement GetObject(JsonElement parent, string name) =>
        GetProperty(parent, name).ValueKind == JsonValueKind.Object ? GetProperty(parent, name) : default;

    private static JsonElement GetProperty(JsonElement parent, string name)
    {
        if (parent.ValueKind != JsonValueKind.Object)
        {
            return default;
        }
        // An exact spelling wins; a case-insensitive match is used only when unambiguous.
        if (parent.TryGetProperty(name, out var exact))
        {
            return exact;
        }
        var matches = parent.EnumerateObject()
            .Where(property => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            .Select(property => property.Value)
            .Take(2)
            .ToArray();
        return matches.Length == 1 ? matches[0] : default;
    }
}
