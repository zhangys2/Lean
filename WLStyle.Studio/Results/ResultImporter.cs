using System.Globalization;
using System.Text.Json;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.Security;
using Contract = WLStyle.Studio.Contracts;

namespace QuantConnect.WLStyle.Studio.ResultImport;

/// <summary>Raised when a result folder cannot be normalized. Never contains a request-supplied absolute path.</summary>
public sealed class ResultImportException : Exception
{
    public ResultImportException(string message, Exception inner = null) : base(message, inner)
    {
    }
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
/// Every path is resolved through A1's RootedPathResolver; no source file is ever written.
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

    public ResultImporter(StudioRootPaths roots, RootedPathResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(roots);
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
    }

    /// <summary>Lists result-folder ids. Unparseable folders are listed with status "unavailable".</summary>
    public IReadOnlyList<ResultListEntry> List()
    {
        var root = _resolver.Resolve(StudioRootPaths.NameOfResults, ".");
        var entries = new List<ResultListEntry>();
        foreach (var directory in Directory.EnumerateDirectories(root).OrderBy(path => path, StringComparer.Ordinal))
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
        if (!Directory.Exists(runDirectory))
        {
            throw new ResultImportException($"Result folder '{id}' does not exist.");
        }

        var files = Directory.GetFiles(runDirectory, "*.json", SearchOption.TopDirectoryOnly);
        var summaryPath = FindSummaryPath(files);
        var resultPath = FindResultPath(id, files, summaryPath);
        if (summaryPath == null && resultPath == null)
        {
            throw new ResultImportException($"Result folder '{id}' has no Lean result JSON.");
        }

        using var summary = summaryPath == null ? null : LoadJson(id, summaryPath);
        using var result = resultPath == null ? null : LoadJson(id, resultPath);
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
                if (File.Exists(expected))
                {
                    return expected;
                }
            }
        }
        // Fixture folders may contain parameter metadata alongside the result; pick the JSON
        // that actually looks like a Lean result rather than the first file by name.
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
                using var candidate = JsonDocument.Parse(File.ReadAllText(path));
                return GetProperty(candidate.RootElement, "State").ValueKind == JsonValueKind.Object
                       || GetProperty(candidate.RootElement, "statistics").ValueKind == JsonValueKind.Object
                       || GetProperty(candidate.RootElement, "Statistics").ValueKind == JsonValueKind.Object;
            }
            catch (JsonException)
            {
                return false;
            }
        });
    }

    private static JsonDocument LoadJson(string id, string path)
    {
        try
        {
            return JsonDocument.Parse(File.ReadAllText(path));
        }
        catch (JsonException exception)
        {
            throw new ResultImportException($"Malformed JSON in result '{id}' artifact '{Path.GetFileName(path)}'.", exception);
        }
    }

    private IReadOnlyList<string> DeriveSymbols(string id, string runDirectory, JsonDocument result)
    {
        var symbols = new HashSet<string>(StringComparer.Ordinal);
        var orderEventsPath = Directory.GetFiles(runDirectory, "*-order-events.json", SearchOption.TopDirectoryOnly)
            .OrderBy(path => path, StringComparer.Ordinal).FirstOrDefault();
        if (orderEventsPath != null)
        {
            using var document = LoadJson(id, orderEventsPath);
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

    private static Contract.MetricSection ReadLeanStatistics(JsonElement statistics)
    {
        var values = new Dictionary<string, Contract.LeanMetricValue>(StringComparer.OrdinalIgnoreCase);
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
        return new Contract.MetricSection(
            values.Count == 0 ? "unavailable" : "available", values);
    }

    private static Contract.RawMetricSection ReadWlStatistics(
        JsonElement statistics, JsonElement runtimeStatistics,
        out IReadOnlyDictionary<string, string> additionalStatistics)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var extras = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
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
        additionalStatistics = extras;
        return new Contract.RawMetricSection(values.Count == 0 ? "unavailable" : "available", values);
    }

    private Contract.ScoreCardSection ReadScoreCard(
        string id, string runDirectory, JsonElement statistics, JsonElement runtime,
        out IReadOnlyList<Contract.ArtifactReference> artifacts)
    {
        var artifactList = new List<Contract.ArtifactReference>();
        var storage = _resolver.Resolve(StudioRootPaths.NameOfResults, $"{id}/storage/wl-scorecard");
        var hasRunStorage = Directory.Exists(_resolver.Resolve(StudioRootPaths.NameOfResults, $"{id}/storage"));
        var missingReason = hasRunStorage ? NotPersisted : NotAttributable;

        var curve = ReadArtifact<Contract.EquityPoint>(
            id, storage, "equity-drawdown.json", "scorecard-equity-drawdown", missingReason, ParseEquityPoint, artifactList);
        var trades = ReadArtifact<Contract.ClosedTrade>(
            id, storage, "closed-trades.json", "scorecard-closed-trades", missingReason, ParseClosedTrade, artifactList);
        var nsf = ReadArtifact<Contract.NsfPosition>(
            id, storage, "nsf-positions.json", "scorecard-nsf-positions", missingReason, ParseNsfPosition, artifactList);

        var any = curve.Availability == "available" || trades.Availability == "available" || nsf.Availability == "available";
        decimal? GetWl(string key) => ParseDecimal(RawText(GetProperty(statistics, key)));

        var section = new Contract.ScoreCardSection(
            any ? "available" : "unavailable",
            any ? null : missingReason,
            ParseDecimal(RawText(GetProperty(statistics, "Start Equity"))),
            ParseDecimal(RawText(GetProperty(statistics, "End Equity"))),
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
            ParseInt(GetWl("WL_TradeCount")),
            ParseInt(GetWl("WL_WinningTradeCount")),
            ParseInt(GetWl("WL_LosingTradeCount")),
            ParseInt(GetWl("WL_BreakEvenTradeCount")),
            ParseInt(GetWl("WL_NsfCount")),
            curve, trades, nsf);

        artifacts = artifactList;
        return section;
    }

    private Contract.ArtifactSection<IReadOnlyList<T>> ReadArtifact<T>(
        string id, string storageDirectory, string fileName, string kind, string missingReason,
        Func<JsonElement, T> parse, List<Contract.ArtifactReference> artifacts)
    {
        var key = "wl-scorecard/" + fileName;
        var physical = _resolver.Resolve(StudioRootPaths.NameOfResults,
            $"{id}/storage/wl-scorecard/{fileName}");
        if (!File.Exists(physical))
        {
            artifacts.Add(new Contract.ArtifactReference(
                kind, key, "object-store-key", "unavailable", missingReason, "application/json"));
            return new Contract.ArtifactSection<IReadOnlyList<T>>("unavailable", missingReason, null);
        }
        try
        {
            using var document = LoadJson(id, physical);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new ResultImportException($"Malformed JSON in result '{id}' artifact '{fileName}'.");
            }
            var rows = document.RootElement.EnumerateArray().Select(parse).ToArray();
            artifacts.Add(new Contract.ArtifactReference(
                kind, $"storage/wl-scorecard/{fileName}", "result-relative", "available", null, "application/json"));
            return new Contract.ArtifactSection<IReadOnlyList<T>>("available", null, rows);
        }
        catch (JsonException exception)
        {
            throw new ResultImportException($"Malformed JSON in result '{id}' artifact '{fileName}'.", exception);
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
        foreach (var path in Directory.GetFiles(runDirectory, "*-order-events.json", SearchOption.TopDirectoryOnly)
                     .OrderBy(path => path, StringComparer.Ordinal))
        {
            yield return ("order-events", path, "application/json");
        }
        foreach (var path in Directory.GetFiles(runDirectory, "log.txt", SearchOption.TopDirectoryOnly))
        {
            yield return ("log", path, "text/plain");
        }
    }

    private static Contract.EquityPoint ParseEquityPoint(JsonElement row) => new(
        ParseUtc(GetProperty(row, "TimeUtc")),
        ParseDecimal(RawText(GetProperty(row, "Equity"))) ?? 0m,
        ParseDecimal(RawText(GetProperty(row, "Drawdown"))) ?? 0m,
        ParseDecimal(RawText(GetProperty(row, "DrawdownPercent"))));

    private static Contract.ClosedTrade ParseClosedTrade(JsonElement row) => new(
        GetString(GetProperty(row, "Symbol")) ?? string.Empty,
        ParseUtc(GetProperty(row, "EntryTimeUtc")),
        ParseUtc(GetProperty(row, "ExitTimeUtc")),
        ParseDecimal(RawText(GetProperty(row, "Quantity"))) ?? 0m,
        ParseDecimal(RawText(GetProperty(row, "EntryPrice"))) ?? 0m,
        ParseDecimal(RawText(GetProperty(row, "ExitPrice"))) ?? 0m,
        ParseDecimal(RawText(GetProperty(row, "Fees"))) ?? 0m,
        ParseDecimal(RawText(GetProperty(row, "EntryBasis"))) ?? 0m,
        ParseDecimal(RawText(GetProperty(row, "NetProfit"))) ?? 0m,
        ParseInt(ParseDecimal(RawText(GetProperty(row, "BarsHeld")))) ?? 0,
        ParseDecimal(RawText(GetProperty(row, "ReturnPercent"))),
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

    private static Contract.NsfPosition ParseNsfPosition(JsonElement row) => new(
        GetString(GetProperty(row, "Symbol")) ?? string.Empty,
        ParseUtc(GetProperty(row, "SignalTimeUtc")),
        GetString(GetProperty(row, "Reason")) ?? string.Empty,
        ParseDecimal(RawText(GetProperty(row, "Quantity"))) ?? 0m);

    private static DateTime ParseUtc(JsonElement element)
    {
        return ParseTimestamp(element)?.UtcDateTime ?? default;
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
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                result[property.Name] = RawText(property.Value) ?? string.Empty;
            }
        }
        return result;
    }

    private static JsonElement GetObject(JsonElement parent, string name) =>
        GetProperty(parent, name).ValueKind == JsonValueKind.Object ? GetProperty(parent, name) : default;

    private static JsonElement GetProperty(JsonElement parent, string name)
    {
        if (parent.ValueKind != JsonValueKind.Object)
        {
            return default;
        }
        foreach (var property in parent.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value;
            }
        }
        return default;
    }
}
