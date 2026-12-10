using System.Text.Json;
using Microsoft.Extensions.Configuration;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.Security;

namespace QuantConnect.WLStyle.Studio.ResultImport;

/// <summary>
/// Read-only access to P5-F chart artifacts under <c>&lt;run&gt;/storage/wl-studio-chart/</c>.
/// Paths are confined to the per-run storage folder; the client never chooses a file path.
/// </summary>
public sealed class StudioChartReader
{
    public const string FolderName = "wl-studio-chart";
    public const string SectionName = "charts";
    public const string NotAvailable = "not available";
    public const string NotAttributable = ResultImporter.NotAttributable;
    public const int MaxSymbolKeyLength = 128;

    /// <summary>Upper bound on the number of chart files one list response may carry.</summary>
    public const int MaxListEntries = 64;

    private static readonly HashSet<string> AllowedStatuses = new(StringComparer.Ordinal)
    {
        "complete", "truncated", "missing", "rejected", "unavailable", "budget-exhausted"
    };

    private readonly string _resultsRoot;
    private readonly ResultImportOptions _options;
    private readonly ResultImporter _importer;

    public StudioChartReader(StudioRootPaths roots, ResultImporter importer, IConfiguration configuration)
        : this(roots, importer, ResultImportOptions.From(configuration))
    {
    }

    public StudioChartReader(StudioRootPaths roots, ResultImporter importer, ResultImportOptions options)
    {
        _resultsRoot = RootedPathResolver.Canonicalize(roots.Results);
        _importer = importer;
        _options = options ?? new ResultImportOptions();
    }

    /// <summary>Lists chart symbols for a published run. Missing folder → unavailable / not available.</summary>
    public ChartListDocument List(string id)
    {
        EnsurePublished(id);
        var storage = ChartStorageDirectory(id, out var missingReason);
        if (storage == null)
        {
            return new ChartListDocument("unavailable", missingReason, Array.Empty<ChartListEntry>());
        }

        var candidates = ResultFileAccess.EnumerateFiles(storage, "*.json")
            .Where(path => ResultFileAccess.IsRegularFile(path))
            .Take(MaxListEntries + 1)
            .ToList();
        var capped = candidates.Count > MaxListEntries;
        if (capped)
        {
            candidates.RemoveRange(MaxListEntries, candidates.Count - MaxListEntries);
        }

        var entries = new List<ChartListEntry>();
        // A list response carries summary fields only, so the request must not parse every artifact in
        // the folder: the files are counted against one cumulative byte budget before each is opened.
        long consumedBytes = 0;
        var byteBudgetHit = false;
        foreach (var path in candidates)
        {
            var fileName = Path.GetFileName(path);
            if (string.Equals(fileName, "budget-exhausted.json", StringComparison.Ordinal))
            {
                continue;
            }
            var key = Path.GetFileNameWithoutExtension(fileName);
            if (!IsSafeSymbolKey(key))
            {
                continue;
            }
            var size = new FileInfo(path).Length;
            if (consumedBytes + size > _options.MaxChartListBytes)
            {
                byteBudgetHit = true;
                break;
            }
            consumedBytes += size;
            try
            {
                using var document = OpenValidated(id, storage, path, key);
                var root = document.RootElement;
                var status = root.GetProperty("status").GetString();
                var display = root.TryGetProperty("symbol", out var symbolProperty)
                    && symbolProperty.ValueKind == JsonValueKind.String
                        ? symbolProperty.GetString()
                        : key;
                var symbolId = root.TryGetProperty("symbolId", out var idProperty)
                    && idProperty.ValueKind == JsonValueKind.String
                        ? idProperty.GetString()
                        : null;
                entries.Add(new ChartListEntry(
                    key,
                    Clamp(display, MaxSymbolKeyLength) ?? key,
                    Clamp(symbolId, MaxSymbolKeyLength),
                    status,
                    size,
                    null));
            }
            catch (Exception exception) when (exception is ResultImportException
                                              or JsonException
                                              or UnauthorizedAccessException
                                              or IOException
                                              or FormatException)
            {
                var reason = exception is ResultImportException safe
                    ? safe.Message
                    : "chart artifact could not be read";
                entries.Add(new ChartListEntry(key, key, null, "unavailable", 0, reason));
            }
        }

        var listReason = byteBudgetHit
            ? $"list stopped after {entries.Count} chart files and {consumedBytes} of "
              + $"{_options.MaxChartListBytes} list bytes; request the chart of one symbol to read it"
            : capped
                ? $"list limited to {MaxListEntries} chart files; more artifacts exist in this run"
                : null;
        // An empty partial list is not a usable list: say so instead of claiming availability.
        // A folder that kept nothing and did not stop on the 64-file cap says the run captured no
        // symbol the list route can show, the same reason the result document's price-bars gives.
        // A capped response is still a usable partial list, and a byte-budget stop keeps its own
        // explanation.
        var empty = entries.Count == 0 && !capped && !byteBudgetHit;
        var availability = empty || (byteBudgetHit && entries.Count == 0) ? "unavailable" : "available";
        var responseReason = empty ? ResultImporter.NoChartCapturedReason : listReason;
        return new ChartListDocument(availability, responseReason, entries);
    }

    /// <summary>Returns the stored artifact JSON after schema and size validation.</summary>
    public JsonDocument Open(string id, string symbolKey)
    {
        EnsurePublished(id);
        if (!IsSafeSymbolKey(symbolKey))
        {
            throw new UnauthorizedAccessException("Path rejected.");
        }
        // The marker document has no bars array; report it as the named missing chart, not a bad import.
        if (string.Equals(symbolKey, "budget-exhausted", StringComparison.Ordinal))
        {
            throw new ResultNotFoundException(NotAvailable);
        }
        var storage = ChartStorageDirectory(id, out var missingReason);
        if (storage == null)
        {
            throw new ResultNotFoundException(missingReason);
        }

        var physical = Path.Combine(storage, symbolKey + ".json");
        if (!File.Exists(physical) || ResultFileAccess.IsLink(physical)
            || !ResultFileAccess.IsRegularFile(physical))
        {
            throw new ResultNotFoundException(NotAvailable);
        }

        return OpenValidated(id, storage, physical, symbolKey);
    }

    private void EnsurePublished(string id)
    {
        if (string.IsNullOrWhiteSpace(id)
            || id.Contains('/') || id.Contains('\\') || id.Contains("..", StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("Path rejected.");
        }
        if (!_importer.IsPublishedResult(id))
        {
            throw new ResultNotFoundException("not found");
        }
        var runDirectory = Path.Combine(_resultsRoot, id);
        if (!Directory.Exists(runDirectory) || ResultFileAccess.IsLink(runDirectory))
        {
            throw new ResultNotFoundException("not found");
        }
    }

    private string ChartStorageDirectory(string id, out string missingReason)
    {
        var runStorage = Path.Combine(_resultsRoot, id, "storage");
        if (!Directory.Exists(runStorage) || ResultFileAccess.IsLink(runStorage))
        {
            missingReason = NotAttributable;
            return null;
        }
        var charts = Path.Combine(runStorage, FolderName);
        if (!Directory.Exists(charts) || ResultFileAccess.IsLink(charts))
        {
            missingReason = NotAvailable;
            return null;
        }
        missingReason = null;
        return charts;
    }

    private JsonDocument OpenValidated(string id, string storageDirectory, string physical, string symbolKey)
    {
        var limitMessage =
            $"chart artifact exceeds the {_options.MaxArtifactBytes} byte limit for result '{id}'.";
        using var stream = ResultFileAccess.OpenRead(physical, storageDirectory);
        if (stream.Length > _options.MaxArtifactBytes)
        {
            throw new ResultLimitException(limitMessage);
        }
        using var bounded = new BoundedReadStream(stream, _options.MaxArtifactBytes, limitMessage);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(bounded, new JsonDocumentOptions { MaxDepth = _options.MaxJsonDepth });
        }
        catch (JsonException exception)
        {
            throw new ResultImportException("chart artifact is malformed", exception);
        }

        try
        {
            ValidateSchema(document.RootElement, symbolKey);
        }
        catch
        {
            document.Dispose();
            throw;
        }
        return document;
    }

    private static void ValidateSchema(JsonElement root, string symbolKey)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ResultImportException("chart artifact root must be an object");
        }
        if (!root.TryGetProperty("schemaVersion", out var version)
            || version.ValueKind != JsonValueKind.Number
            || version.GetInt32() != 1)
        {
            throw new ResultImportException("chart artifact schemaVersion must be 1");
        }
        if (!root.TryGetProperty("status", out var statusProperty)
            || statusProperty.ValueKind != JsonValueKind.String
            || !AllowedStatuses.Contains(statusProperty.GetString() ?? string.Empty))
        {
            throw new ResultImportException("chart artifact status is missing or unsupported");
        }
        if (!root.TryGetProperty("bars", out var bars) || bars.ValueKind != JsonValueKind.Array)
        {
            throw new ResultImportException("chart artifact bars must be an array");
        }
        if (!root.TryGetProperty("markers", out var markers) || markers.ValueKind != JsonValueKind.Array)
        {
            throw new ResultImportException("chart artifact markers must be an array");
        }
        if (!root.TryGetProperty("indicators", out var indicators) || indicators.ValueKind != JsonValueKind.Array)
        {
            throw new ResultImportException("chart artifact indicators must be an array");
        }
        if (!root.TryGetProperty("truncations", out var truncations) || truncations.ValueKind != JsonValueKind.Array)
        {
            throw new ResultImportException("chart artifact truncations must be an array");
        }
        // Optional consistency: keyIdentity maps to the file stem when present.
        if (root.TryGetProperty("keyIdentity", out var keyIdentity)
            && keyIdentity.ValueKind == JsonValueKind.String)
        {
            var mapped = ChartFileStem(keyIdentity.GetString() ?? string.Empty);
            if (!string.IsNullOrEmpty(mapped)
                && !string.Equals(mapped, symbolKey, StringComparison.Ordinal))
            {
                throw new ResultImportException("chart artifact keyIdentity does not match the requested symbol");
            }
        }
    }

    public static bool IsSafeSymbolKey(string symbol)
    {
        if (string.IsNullOrEmpty(symbol) || symbol.Length > MaxSymbolKeyLength)
        {
            return false;
        }
        foreach (var character in symbol)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-'))
            {
                return false;
            }
        }
        return true;
    }

    private static string Clamp(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
        {
            return value;
        }
        return value.Substring(0, maxLength);
    }

    private static string ChartFileStem(string identity)
    {
        if (string.IsNullOrEmpty(identity))
        {
            return string.Empty;
        }
        var chars = identity.Select(character =>
            char.IsAsciiLetterOrDigit(character) || character is '.' or '-'
                ? character
                : '_').ToArray();
        return new string(chars);
    }
}

public sealed record ChartListDocument(
    string Availability,
    string Reason,
    IReadOnlyList<ChartListEntry> Symbols);

public sealed record ChartListEntry(
    string Key,
    string Symbol,
    string SymbolId,
    string Status,
    long SizeBytes,
    string Reason);
