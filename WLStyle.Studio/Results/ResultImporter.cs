using System.Buffers;
using System.Globalization;
using System.Text;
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
    /// <summary>The artifact is this run's own, but the attempt to read it failed for an I/O reason.</summary>
    public const string ScoreCardReadFailedReason = "the scorecard artifact could not be read";
    public const string ProvisionalOptimizer = "provisional-pr-9";
    /// <summary>Key used in additionalStatistics when the source status casing was normalized.</summary>
    public const string StatusRawKey = "state.status (raw)";

    private static readonly Dictionary<string, string> CanonicalStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Completed"] = "Completed",
        ["Running"] = "Running",
        ["Stopped"] = "Stopped",
        ["NotStarted"] = "NotStarted",
        ["Preparing"] = "Preparing",
        ["Canceled"] = "Canceled",
        ["Failed"] = "Failed",
        ["Deleted"] = "Deleted",
        ["Error"] = "Error"
    };

    private static string NormalizeStatus(string status) =>
        CanonicalStatuses.TryGetValue(status, out var canonical) ? canonical : status;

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
    private readonly ResultDocumentCache _cache = new();

    /// <summary>
    /// Test seams. They are only set by the regression suite to simulate a race (a file deleted
    /// between enumeration and open, or a file growing after its length was checked).
    /// </summary>
    internal Func<Stream, Stream> ReadStreamTransform { get; set; }
    internal Action FilesEnumeratedHook { get; set; }
    internal Action ChartListingHook { get; set; }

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
        // Same canonical identity A1 pins in RootedPathResolver's constructor: the opened-handle
        // comparison must use the real root, not a configured directory alias.
        _resultsRoot = RootedPathResolver.Canonicalize(roots.Results);
        _options = options ?? new ResultImportOptions();
    }

    /// <summary>
    /// Lists result-folder ids. Unparseable folders are listed with status "unavailable".
    /// Studio-owned run folders (sentinel + manifest) appear only when the runner has committed
    /// <c>completed</c>; failed, cancelled, in-progress and interrupted runs stay on /api/runs.
    /// Folders without a Studio manifest (imported results) are unchanged.
    /// </summary>
    public IReadOnlyList<ResultListEntry> List()
    {
        // A1's hardened resolver rejects "." and excludes the root itself, so enumerate the
        // canonical root directly and resolve each child folder name through A1 instead.
        var entries = new List<ResultListEntry>();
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
            if (!IsPublishedResult(id))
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

    /// <summary>
    /// True when this folder may be served as a results document. The coordinator still calls
    /// <see cref="Import"/> / <see cref="TryImport"/> during finalization without this gate.
    /// </summary>
    public bool IsPublishedResult(string id)
    {
        if (string.IsNullOrWhiteSpace(id)
            || id.Contains('/') || id.Contains('\\') || id.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }
        var runDirectory = Path.Combine(_resultsRoot, id);
        const long MaxManifestBytes = 64 * 1024;
        var sentinel = Path.Combine(runDirectory, ".run-owned");
        var manifestPath = Path.Combine(runDirectory, "manifest.json");
        if (!File.Exists(sentinel) || !File.Exists(manifestPath))
        {
            // Not a Studio-owned run folder: imported / foreign results stay visible.
            return true;
        }
        try
        {
            using var manifestStream = ResultFileAccess.OpenRead(manifestPath, runDirectory);
            if (manifestStream.Length > MaxManifestBytes)
            {
                return false;
            }
            try
            {
                using var boundedManifest = new BoundedReadStream(
                    manifestStream, MaxManifestBytes, "manifest.json is too large");
                using var document = JsonDocument.Parse(boundedManifest);
                if (!document.RootElement.TryGetProperty("status", out var statusProperty)
                    || statusProperty.ValueKind != JsonValueKind.String)
                {
                    return false;
                }
                return string.Equals(statusProperty.GetString(), "completed", StringComparison.Ordinal);
            }
            catch (ResultLimitException)
            {
                return false;
            }
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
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

        // Check the *configured* run path before A1 canonicalizes it: A1 follows an in-root alias
        // to its target, after which the name no longer looks like a link. List skips those aliases,
        // so direct lookup must skip them too.
        var configuredRun = Path.Combine(_resultsRoot, id);
        if (ResultFileAccess.IsLink(configuredRun))
        {
            throw new UnauthorizedAccessException("A symlinked result folder is not an importable run.");
        }

        // Resolve through A1's resolver; this rejects traversal, absolute paths and symlink escapes.
        var runDirectory = _resolver.Resolve(StudioRootPaths.NameOfResults, id);
        if (!Directory.Exists(runDirectory))
        {
            throw new ResultNotFoundException($"Result folder '{id}' does not exist.");
        }

        // A paged read of one result asks for this also once per page. Serve repeated reads from a
        // document imported once, as long as the files it was built from (name, length, mtime) are
        // unchanged, so a rewritten result is imported again rather than served stale.
        var fingerprint = Fingerprint(runDirectory);
        if (fingerprint == null)
        {
            return ImportUncached(id, configuredRun, runDirectory, out _);
        }
        var cached = _cache.Get(id, fingerprint);
        if (cached != null)
        {
            return cached;
        }
        lock (_cache.Gate(id))
        {
            cached = _cache.Get(id, fingerprint);
            if (cached != null)
            {
                return cached;
            }
            var document = ImportUncached(id, configuredRun, runDirectory, out var cacheable);
            // Only a completely imported document is cached, only when every artifact read succeeded,
            // and only when nothing it read changed while it was being read: a half-read artifact or a
            // read that failed for an I/O reason must never be pinned by a fingerprint.
            if (cacheable
                && string.Equals(fingerprint, Fingerprint(runDirectory), StringComparison.Ordinal))
            {
                _cache.Set(id, fingerprint, document);
            }
            return document;
        }
    }

    private Contract.StudioResultDocument ImportUncached(
        string id, string configuredRun, string runDirectory, out bool cacheable)
    {
        // An artifact read can fail for a reason a later attempt would survive (a locked or briefly
        // unreadable file) while its name, length and mtime are unchanged. Such a document is served
        // for this call but not cached, so the next read tries the files again.
        var reads = new TransientReadTracker();
        // Enumeration skips symlinked entries, but an explicitly named result artifact must be
        // rejected rather than silently ignored in favour of another file. Check the configured
        // path as well as the canonical one before A1 follows the link.
        foreach (var name in new[] { "result.json", "summary.json" })
        {
            var configuredNamed = Path.Combine(configuredRun, name);
            var named = Path.Combine(runDirectory, name);
            if (File.Exists(configuredNamed) && ResultFileAccess.IsLink(configuredNamed))
            {
                throw new UnauthorizedAccessException("A symlinked result artifact is not importable.");
            }
            if (File.Exists(named) && ResultFileAccess.IsLink(named))
            {
                throw new UnauthorizedAccessException("A symlinked result artifact is not importable.");
            }
        }

        var files = ResultFileAccess.EnumerateFiles(runDirectory, "*.json").ToArray();
        FilesEnumeratedHook?.Invoke();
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

        var rawStatus = GetString(GetProperty(state, "Status")) ?? string.Empty;
        var run = new Contract.RunIdentity(
            id,
            ParseTimestamp(GetProperty(state, "StartTime")),
            ParseTimestamp(GetProperty(state, "EndTime")),
            NormalizeStatus(rawStatus));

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
            new Contract.SourceValue<decimal?>(null, NotRecorded));

        var leanStatistics = ReadLeanStatistics(statistics);
        var wl = ReadWlStatistics(statistics, runtime, out var additionalStatistics);
        // Rule 7: normalize the status enum's casing for consumers, but never lose the producer's
        // original spelling. Characterize the raw value only when normalization changed it.
        var normalizedStatus = NormalizeStatus(rawStatus);
        if (!string.IsNullOrEmpty(rawStatus)
            && !string.Equals(rawStatus, normalizedStatus, StringComparison.Ordinal))
        {
            additionalStatistics[StatusRawKey] = rawStatus;
        }
        var additional = new VerbatimMetricDictionary<string>(additionalStatistics);
        var scoreCard = ReadScoreCard(id, runDirectory, statistics, runtime, reads, out var scoreCardArtifacts);
        var artifacts = BuildArtifacts(id, runDirectory, summaryPath, resultPath, scoreCardArtifacts, reads);

        // A read that failed for an I/O reason leaves the document honest for this call but unfit to
        // pin: the failure is not a property of the file stats the fingerprint compares.
        cacheable = !reads.Occurred;

        return new Contract.StudioResultDocument(
            1,
            run,
            strategy,
            configurationDoc,
            artifacts,
            leanStatistics,
            wl,
            additional,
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

    /// <summary>
    /// Identity of the files one import reads: the run folder's own entries, the scorecard storage,
    /// and the chart folder whose presence decides the price-bars reference. Comparing it costs a
    /// directory scan and stats; re-reading the artifacts costs their full parse. Null when the
    /// folder cannot be scanned, which disables caching for that call.
    /// </summary>
    private static string Fingerprint(string runDirectory)
    {
        try
        {
            var builder = new System.Text.StringBuilder();
            AppendFingerprint(builder, runDirectory, string.Empty);
            // Both nested folders are read only through this run's own storage: a linked storage or
            // folder is refused by the readers, so its link bit is recorded and its target is never
            // enumerated or statted.
            var storage = Path.Combine(runDirectory, "storage");
            if (!ResultFileAccess.IsLink(storage))
            {
                AppendFingerprint(
                    builder, Path.Combine(storage, "wl-scorecard"), "wl-scorecard/");
                AppendFingerprint(
                    builder, Path.Combine(storage, StudioChartReader.FolderName),
                    StudioChartReader.FolderName + "/");
            }
            return builder.ToString();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Fingerprinting is an optimisation: an unreadable folder must still import (and fail)
            // through the same path as before rather than fail here with a different error.
            return null;
        }
    }

    private static void AppendFingerprint(System.Text.StringBuilder builder, string directory, string prefix)
    {
        // A directory replaced by a symlink is a different input even when its target holds the same
        // names, lengths and times: the readers refuse the link. Record that bit and stop here.
        var linked = ResultFileAccess.IsLink(directory);
        builder.Append(prefix).Append(".link\u001f").Append(linked ? 'L' : 'D').Append('\u001e');
        if (linked || !Directory.Exists(directory))
        {
            return;
        }
        var entries = Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.TopDirectoryOnly)
            .OrderBy(entry => entry, StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var info = new FileInfo(entry);
            builder.Append(prefix).Append(Path.GetFileName(entry)).Append('\u001f')
                .Append(info.Exists ? info.Length : -1).Append('\u001f')
                .Append(info.Exists ? info.LastWriteTimeUtc.Ticks : 0).Append('\u001f')
                .Append(ResultFileAccess.IsLink(entry) ? 'L' : '-').Append('\u001e');
        }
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
                var configuredExpected = Path.Combine(_resultsRoot, id, baseName + ".json");
                var expected = _resolver.Resolve(StudioRootPaths.NameOfResults, $"{id}/{baseName}.json");
                if (File.Exists(configuredExpected) && !ResultFileAccess.IsLink(configuredExpected)
                                                    && !ResultFileAccess.IsLink(expected))
                {
                    return expected;
                }
            }
        }
        // Fixture folders may contain parameter metadata alongside the result; pick the JSON
        // that actually looks like a Lean result rather than the first file by name. Oversized
        // or deeply nested candidates are skipped rather than read into memory.
        ResultLimitException probeLimit = null;
        var selected = files.FirstOrDefault(path =>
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
            catch (ResultLimitException limit)
            {
                probeLimit = limit;
                return false;
            }
            catch (ResultImportException)
            {
                return false;
            }
        });
        if (selected == null && probeLimit != null)
        {
            // The only candidate was rejected by the probe ceiling: report the limit, not a
            // misleading "no Lean result JSON".
            throw new ResultLimitException(probeLimit.Message, probeLimit);
        }
        return selected;
    }

    private JsonDocument LoadJson(string id, string path, long byteLimit, string label, string root = null)
    {
        var limitMessage = $"{label} exceeds the {byteLimit} byte limit for result '{id}'.";
        try
        {
            using var stream = ResultFileAccess.OpenRead(path, root ?? _resultsRoot);
            var source = ReadStreamTransform?.Invoke(stream) ?? stream;
            try
            {
                if (source.Length > byteLimit)
                {
                    throw new ResultLimitException(limitMessage);
                }

                // The wrapper, not the pre-check, is the enforcement point: the parser can never
                // consume more than the budget even if the file grows after the length check.
                using var bounded = new BoundedReadStream(source, byteLimit, limitMessage);
                return JsonDocument.Parse(bounded, new JsonDocumentOptions { MaxDepth = _options.MaxJsonDepth });
            }
            finally
            {
                if (!ReferenceEquals(source, stream))
                {
                    source.Dispose();
                }
            }
        }
        catch (JsonException exception) when (exception.Message.Contains("depth", StringComparison.OrdinalIgnoreCase)
                                               || exception.Message.Contains("exceed", StringComparison.OrdinalIgnoreCase)
                                               || exception.Message.Contains("maximum", StringComparison.OrdinalIgnoreCase))
        {
            throw new ResultLimitException(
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
        out Dictionary<string, string> additionalStatistics)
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
        additionalStatistics = extras;
        var metrics = new VerbatimMetricDictionary<string>(values);
        return new Contract.RawMetricSection(metrics.Count == 0 ? "unavailable" : "available", metrics);
    }

    private Contract.ScoreCardSection ReadScoreCard(
        string id, string runDirectory, JsonElement statistics, JsonElement runtime,
        TransientReadTracker reads,
        out IReadOnlyList<Contract.ArtifactReference> artifacts)
    {
        var artifactList = new List<Contract.ArtifactReference>();
        // Authoritative storage is this run's own <run>/storage/wl-scorecard. Build it from the
        // canonical results root and check links BEFORE A1 would canonicalize them away: a run
        // whose storage aliases another run must not inherit that run's rows or scalars.
        var runStorage = Path.Combine(_resultsRoot, id, "storage");
        var storage = Path.Combine(runStorage, "wl-scorecard");
        var hasRunStorage = Directory.Exists(runStorage) && !ResultFileAccess.IsLink(runStorage)
                            && (!Directory.Exists(storage) || !ResultFileAccess.IsLink(storage));
        var missingReason = hasRunStorage ? NotPersisted : NotAttributable;
        Contract.ArtifactSection<IReadOnlyList<Contract.EquityPoint>> curve;
        Contract.ArtifactSection<IReadOnlyList<Contract.ClosedTrade>> trades;
        Contract.ArtifactSection<IReadOnlyList<Contract.NsfPosition>> nsf;
        if (!hasRunStorage)
        {
            // Never open anything below an aliased storage root: the rows would belong to the run
            // being pointed at, not to this run. Reuse the normal section construction below so
            // all scalars stay null while summary-derived statistics remain independent.
            void Unavailable(string fileName, string kind)
            {
                artifactList.Add(new Contract.ArtifactReference(
                    kind, "wl-scorecard/" + fileName, "object-store-key", "unavailable",
                    NotAttributable, "application/json"));
            }
            Unavailable("equity-drawdown.json", "scorecard-equity-drawdown");
            Unavailable("closed-trades.json", "scorecard-closed-trades");
            Unavailable("nsf-positions.json", "scorecard-nsf-positions");
            curve = new Contract.ArtifactSection<IReadOnlyList<Contract.EquityPoint>>("unavailable", NotAttributable, null);
            trades = new Contract.ArtifactSection<IReadOnlyList<Contract.ClosedTrade>>("unavailable", NotAttributable, null);
            nsf = new Contract.ArtifactSection<IReadOnlyList<Contract.NsfPosition>>("unavailable", NotAttributable, null);
        }
        else
        {
            curve = ReadArtifact(
                id, storage, "equity-drawdown.json", "scorecard-equity-drawdown", missingReason,
                ParseEquityPoint, artifactList, reads);
            trades = ReadArtifact(
                id, storage, "closed-trades.json", "scorecard-closed-trades", missingReason,
                ParseClosedTrade, artifactList, reads);
            nsf = ReadArtifact(
                id, storage, "nsf-positions.json", "scorecard-nsf-positions", missingReason,
                ParseNsfPosition, artifactList, reads);
        }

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

    /// <summary>
    /// One import's record of a read that failed for an I/O reason. The document still describes the
    /// failure, but it is not pinned in the cache: the file stats the fingerprint compares can be
    /// unchanged while a locked or unreadable file imports on the next attempt.
    /// </summary>
    private sealed class TransientReadTracker
    {
        public bool Occurred { get; set; }
    }

    private Contract.ArtifactSection<IReadOnlyList<T>> ReadArtifact<T>(
        string id, string storageDirectory, string fileName, string kind, string missingReason,
        Func<JsonElement, int, T> parse, List<Contract.ArtifactReference> artifacts,
        TransientReadTracker reads)
    {
        var key = "wl-scorecard/" + fileName;
        var physical = Path.Combine(storageDirectory, fileName);
        if (!File.Exists(physical) || ResultFileAccess.IsLink(physical))
        {
            artifacts.Add(new Contract.ArtifactReference(
                kind, key, "object-store-key", "unavailable", missingReason, "application/json"));
            return new Contract.ArtifactSection<IReadOnlyList<T>>("unavailable", missingReason, null);
        }

        try
        {
            // Contain the opened descriptor inside this run's scorecard directory, not the whole
            // results root. The handle resolves the real target even if the name was swapped.
            using var document = LoadJson(
                id, physical, _options.MaxArtifactBytes, "scorecard artifact", storageDirectory);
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
        catch (Exception exception) when (exception is ArtifactRowException or ResultImportException
                                          or JsonException or UnauthorizedAccessException or IOException)
        {
            // An I/O failure says nothing about the artifact's content: the same bytes may import on
            // the next attempt, so this document must not be cached. A malformed artifact is stable.
            if (exception is IOException or UnauthorizedAccessException)
            {
                reads.Occurred = true;
            }
            var reason = exception switch
            {
                ArtifactRowException row => $"malformed artifact: {fileName} row {row.Row} field {row.Field}",
                // Every ResultImportException message is importer-owned and safe. Framework I/O
                // and JSON messages are not: keep their details server-side instead of echoing.
                ResultImportException safe => safe.Message,
                IOException or UnauthorizedAccessException => ScoreCardReadFailedReason,
                _ => $"malformed artifact: {fileName}"
            };
            artifacts.Add(new Contract.ArtifactReference(
                kind, key, "object-store-key", "unavailable", reason, "application/json"));
            return new Contract.ArtifactSection<IReadOnlyList<T>>("unavailable", reason, null);
        }
    }

    private IReadOnlyList<Contract.ArtifactReference> BuildArtifacts(
        string id, string runDirectory, string summaryPath, string resultPath,
        IReadOnlyList<Contract.ArtifactReference> scoreCardArtifacts, TransientReadTracker reads)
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
        artifacts.Add(PriceChartReference(runDirectory, reads));
        artifacts.Add(new Contract.ArtifactReference(
            "monthly-returns", "monthly-returns", "unavailable", "unavailable",
            "WLBacktestReport does not expose a monthly return series", null));
        artifacts.Add(new Contract.ArtifactReference(
            "annual-returns", "annual-returns", "unavailable", "unavailable",
            "WLBacktestReport does not expose an annual return series", null));
        return artifacts;
    }

    /// <summary>
    /// The per-symbol price chart reference. Those artifacts are read through their own contract, so this
    /// only says whether the run captured any and points at the route that lists them; a result without a
    /// chart folder says so rather than claiming the artifacts are never emitted.
    /// </summary>
    private Contract.ArtifactReference PriceChartReference(string runDirectory, TransientReadTracker reads)
    {
        // The same folder and file rules the chart reader applies before it lists anything.
        var storage = Path.Combine(runDirectory, "storage");
        var charts = Path.Combine(storage, StudioChartReader.FolderName);
        var captured = false;
        var reason = NoChartCapturedReason;
        if (Directory.Exists(storage) && !ResultFileAccess.IsLink(storage)
            && Directory.Exists(charts) && !ResultFileAccess.IsLink(charts))
        {
            try
            {
                ChartListingHook?.Invoke();
                // Count only files the list route would keep: the budget marker is not a symbol, and
                // neither is a stem the route rejects.
                captured = ResultFileAccess.EnumerateFiles(charts, "*.json").Any(IsListedChartFile);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A folder that cannot be listed says nothing about the rest of the result: report the
                // chart artifact as unavailable instead of failing the whole import, without echoing
                // the framework's message.
                reads.Occurred = true;
                reason = ChartListingFailedReason;
            }
        }
        return new Contract.ArtifactReference(
            "price-bars", "charts", "chart-list-route",
            captured ? "available" : "unavailable",
            captured ? null : reason,
            "application/json");
    }

    internal const string NoChartCapturedReason =
        "no per-symbol chart artifact was captured for this run";

    private const string ChartListingFailedReason =
        "the captured chart artifacts could not be listed for this run";

    /// <summary>True when <see cref="StudioChartReader.List"/> would keep this chart file.</summary>
    private static bool IsListedChartFile(string path)
    {
        if (!ResultFileAccess.IsRegularFile(path))
        {
            return false;
        }
        var fileName = Path.GetFileName(path);
        if (string.Equals(fileName, "budget-exhausted.json", StringComparison.Ordinal))
        {
            return false;
        }
        return StudioChartReader.IsSafeSymbolKey(Path.GetFileNameWithoutExtension(fileName));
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
        ParseOptionalDecimal(row, "DrawdownPercent", index));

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
        ParseOptionalDecimal(row, "ReturnPercent", index),
        ReadDirection(row),
        ReadRecordedDecimal(row, "Mae", index),
        ReadRecordedDecimal(row, "Mfe", index),
        ReadRecordedDecimal(row, "MaePercent", index),
        ReadRecordedDecimal(row, "MfePercent", index))
    {
        EntrySource = ReadOrderSource(row, "EntrySource", index),
        ExitSource = ReadOrderSource(row, "ExitSource", index)
    };

    /// <summary>
    /// The longest file name an artifact may name, in UTF-16 code units: the unit the importer and
    /// the view both count. A supplementary character costs two units. These filesystems cap a name
    /// at 255 bytes, and UTF-8 takes at least one byte per code unit, so nothing longer could have
    /// been emitted.
    /// </summary>
    private const int MaxSourceFileNameLength = 255;

    /// <summary>
    /// Characters that read as a path separator to a person but are not one to the filesystem: a
    /// published artifact must not be able to show a directory as if it were a plain file name.
    /// </summary>
    private static readonly char[] SourceSeparatorLookalikes =
    {
        '\u2215', // division slash
        '\u2044', // fraction slash
        '\u29f8', // big solidus
        '\u2571', // box drawings light diagonal upper right to lower left
        '\u2216', // set minus (backslash-like)
        '\uff0f', // fullwidth solidus
        '\uff3c'  // fullwidth reverse solidus
    };

    /// <summary>
    /// Reads an optional <c>{File, Line}</c> order source. The producer publishes the plain file name
    /// of the strategy source that placed the order and the line within it, so anything that is not
    /// that - a path, a dot-dot, a control character, a separator lookalike, a negative or oversized
    /// line, a non-string name - rejects the closed-trade section rather than being displayed.
    /// </summary>
    private static Contract.OrderSource ReadOrderSource(JsonElement row, string field, int index)
    {
        if (!TryReadField(row, field, out var value, out var ambiguous))
        {
            if (ambiguous) throw new ArtifactRowException(index, field);
            return null;
        }
        if (value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Object) throw new ArtifactRowException(index, field);

        if (!TryReadField(value, "File", out var file, out ambiguous) || ambiguous
            || file.ValueKind != JsonValueKind.String)
        {
            throw new ArtifactRowException(index, field);
        }
        if (!TryReadField(value, "Line", out var line, out ambiguous) || ambiguous
            || line.ValueKind != JsonValueKind.Number || !line.TryGetInt32(out var lineNumber)
            || lineNumber <= 0)
        {
            throw new ArtifactRowException(index, field);
        }

        string name;
        try
        {
            name = file.GetString();
        }
        catch (InvalidOperationException)
        {
            // An escaped unpaired surrogate is not text System.Text.Json can read as a string, so it
            // is not a name either; reject the row rather than letting the decoder exception escape.
            throw new ArtifactRowException(index, field);
        }
        if (!IsPlainFileName(name))
        {
            throw new ArtifactRowException(index, field);
        }
        return new Contract.OrderSource(name, lineNumber);
    }

    /// <summary>
    /// A file name only: one path component, printable, bounded, and not a dot-dot. Characters are
    /// decoded as scalars, so a supplementary-plane character stored as a surrogate pair is legal and
    /// an unpaired surrogate is not a character at all. The engine keeps a private copy of this rule
    /// in OrderSourceOf (Algorithm.WLStyle/WLStrategyBase.cs), which cannot reference this assembly,
    /// so a name rejected here is never published; keep the two in sync.
    /// </summary>
    private static bool IsPlainFileName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxSourceFileNameLength) return false;
        if (name is "." or "..") return false;
        if (name[0] == ' ' || name[name.Length - 1] == ' ') return false;
        var remaining = name.AsSpan();
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out var rune, out var consumed) != OperationStatus.Done)
            {
                // An unpaired high or low surrogate: UTF-16 that is not a character.
                return false;
            }
            if (rune.Value is '/' or '\\') return false;
            if (Rune.IsControl(rune)) return false;
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or UnicodeCategory.PrivateUse
                or UnicodeCategory.OtherNotAssigned)
            {
                return false;
            }
            if (rune.IsBmp && Array.IndexOf(SourceSeparatorLookalikes, (char)rune.Value) >= 0) return false;
            remaining = remaining[consumed..];
        }
        return true;
    }

    /// <summary>
    /// Finds one property by a case-insensitive match that must be unique, so both the producer's
    /// PascalCase and the API's camelCase spelling read the same field. Two live spellings of the same
    /// field is not a guess this parser makes: it rejects the row.
    /// </summary>
    private static bool TryReadField(JsonElement parent, string name, out JsonElement value, out bool ambiguous)
    {
        ambiguous = false;
        value = default;
        if (parent.ValueKind != JsonValueKind.Object) return false;
        var matches = parent.EnumerateObject()
            .Where(property => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (matches.Length == 1)
        {
            value = matches[0].Value;
            return true;
        }
        // Two live spellings of one field is a row the producer could not have meant either way.
        ambiguous = matches.Length > 1;
        return false;
    }

    /// <summary>
    /// Trade excursions are newer than the P4 wire shape. An artifact written before them has no such
    /// field at all, which is not a recorded zero: keep it null with a reason. A field that is present
    /// but unparsable is malformed and rejects the section like every other required value.
    /// </summary>
    private static Contract.SourceValue<decimal?> ReadRecordedDecimal(JsonElement row, string field, int index)
    {
        var value = GetProperty(row, field);
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return new Contract.SourceValue<decimal?>(null, NotRecorded);
        }
        return new Contract.SourceValue<decimal?>(ParseArtifactDecimal(RawText(value))
            ?? throw new ArtifactRowException(index, field), null);
    }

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
        return ParseArtifactDecimal(RawText(Required(row, field, index)))
               ?? throw new ArtifactRowException(index, field);
    }

    private static decimal? ParseOptionalDecimal(JsonElement row, string field, int index)
    {
        var value = GetProperty(row, field);
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return null;
        }
        // Present but invalid is not the same as absent: reject the whole section.
        return ParseArtifactDecimal(RawText(value))
               ?? throw new ArtifactRowException(index, field);
    }

    private static int ParseRequiredInt(JsonElement row, string field, int index)
    {
        var value = ParseArtifactDecimal(RawText(Required(row, field, index)));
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

    /// <summary>
    /// Artifact numbers are strict invariant-culture scalars: no grouping separators and no comma
    /// stripping. A malformed supplied value is never turned into a fabricated number or null.
    /// </summary>
    private static decimal? ParseArtifactDecimal(string text)
    {
        return decimal.TryParse(text,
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
