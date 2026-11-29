using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.ResultImport;
using QuantConnect.WLStyle.Studio.Security;
using Contract = WLStyle.Studio.Contracts;

namespace QuantConnect.WLStyle.Studio.Backtests;

public static class RunStatus
{
    public const string Queued = "queued";
    public const string Starting = "starting";
    public const string Running = "running";
    public const string Finalizing = "finalizing";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
    public const string Interrupted = "interrupted";

    public static readonly string[] All =
    {
        Queued, Starting, Running, Finalizing, Completed, Failed, Cancelled, Interrupted
    };

    public static bool IsTerminal(string status) => status is Completed or Failed or Cancelled or Interrupted;
}

/// <summary>Safe, allowlisted browser diagnostics. No raw stdout, stderr or exception text.</summary>
public static class FailureCodes
{
    public const string None = "none";
    public const string LaunchFailed = "launch-failed";
    public const string ConfigFailed = "config-failed";
    public const string BuildChanged = "build-changed";
    public const string Timeout = "timeout";
    public const string Cancelled = "cancelled";
    public const string EngineError = "engine-error";
    public const string ResultMissing = "result-missing";
    public const string ResultIncomplete = "result-incomplete";
    public const string ReapTimeout = "reap-timeout";
    public const string Shutdown = "shutdown";
    public const string UnknownError = "unknown-error";

    public static readonly string[] All =
    {
        None, LaunchFailed, ConfigFailed, BuildChanged, Timeout, Cancelled, EngineError, ResultMissing,
        ResultIncomplete, ReapTimeout, Shutdown, UnknownError
    };
}

public sealed record RunEvent(
    long Sequence, DateTimeOffset AtUtc, string Phase, string Level, string Code,
    IReadOnlyDictionary<string, long> Counters);

public sealed record RequestedSettings(
    string[] Symbols, string Resolution, string Start, string End, string Cash,
    string Margin, string Sizer, string Commission, string Slippage,
    Dictionary<string, string> Parameters);

/// <summary>On-disk manifest. It is never serialized to the browser directly; see <see cref="RunView"/>.</summary>
public sealed record RunManifest
{
    public string Id { get; set; } = string.Empty;
    public string Status { get; set; } = RunStatus.Queued;
    public string Phase { get; set; } = RunStatus.Queued;
    public string Strategy { get; set; } = string.Empty;
    public string Dataset { get; set; } = string.Empty;
    public string[] Symbols { get; set; } = Array.Empty<string>();
    public string Resolution { get; set; } = string.Empty;
    public string StartDate { get; set; } = string.Empty;
    public string EndDate { get; set; } = string.Empty;
    public decimal StartingCapital { get; set; }
    public decimal MarginFactor { get; set; }
    public string Sizer { get; set; } = string.Empty;
    public decimal CommissionPerShare { get; set; }
    public decimal SlippagePercent { get; set; }
    public Dictionary<string, string> Parameters { get; set; } = new(StringComparer.Ordinal);
    public RequestedSettings Requested { get; set; } = new(
        Array.Empty<string>(), "", "", "", "", "", "", "", "", new Dictionary<string, string>());
    public EffectiveSettings Effective { get; set; } = EffectiveSettings.Unknown();
    public string BuildAssembly { get; set; } = string.Empty;
    public string LaunchedAssembly { get; set; } = string.Empty;
    public string BuildDigest { get; set; } = "unavailable";
    public string SourceRevision { get; set; } = "unavailable";
    public string BuiltType { get; set; } = string.Empty;
    public string ConfigPath { get; set; } = string.Empty;
    public string StdoutPath { get; set; } = string.Empty;
    public string StderrPath { get; set; } = string.Empty;
    public string ResultId { get; set; } = string.Empty;
    public string FailureCode { get; set; } = FailureCodes.None;
    public string FailureReason { get; set; } = FailureCodes.None;
    public int? ExitCode { get; set; }
    public long LastEventSequence { get; set; }
    public long EventsDropped { get; set; }
    public DateTimeOffset CreatedUtc { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; }
    public DateTimeOffset? StartedUtc { get; set; }
    public DateTimeOffset? CompletedUtc { get; set; }
    public List<RunEvent> Events { get; set; } = new();
}

/// <summary>
/// Reads and writes manifests beneath the configured results root only. Every owned path is
/// checked component by component against its own run folder before any link is followed, and
/// a run folder is always freshly created; an existing folder is never adopted.
/// </summary>
public sealed class RunStore
{
    public const string ManifestName = "manifest.json";
    public const string OwnedSentinel = ".run-owned";
    public const long MaxManifestBytes = 4 * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    [DllImport("libc", SetLastError = true)]
    private static extern int mkdir(string path, uint mode);

    [DllImport("libc", SetLastError = true)]
    private static extern int open(string path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int fsync(int fd);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);

    private readonly StudioRootPaths _roots;
    private readonly RootedPathResolver _resolver;
    private readonly int _maxEvents;
    private string _resultsRoot;

    /// <summary>Does no disk I/O.</summary>
    public RunStore(StudioRootPaths roots, RootedPathResolver resolver, int maxEvents = 200)
    {
        _roots = roots ?? throw new ArgumentNullException(nameof(roots));
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _maxEvents = Math.Max(10, maxEvents);
    }

    /// <summary>
    /// A1's hardened resolver rejects "." and excludes the root itself, so the canonical root is
    /// enumerated directly (as A2 does) and each child name goes through the resolver.
    /// </summary>
    private string ResultsRoot => _resultsRoot ??= RootedPathResolver.Canonicalize(_roots.Results);

    public string RunDirectory(string id)
    {
        ValidateId(id);
        var configured = Path.Combine(ResultsRoot, id);
        if (ResultFileAccess.IsLink(configured))
        {
            throw new UnauthorizedAccessException("A run folder may not be a symbolic link.");
        }
        return _resolver.Resolve(StudioRootPaths.NameOfResults, id);
    }

    /// <summary>
    /// A path owned by one run. Each configured component below the run folder must not be a link,
    /// and the resolved path must stay inside that run's own folder (not merely the results root).
    /// </summary>
    public string Leaf(string id, string relative)
    {
        ValidateId(id);
        if (string.IsNullOrWhiteSpace(relative) || relative.Contains('\0') || relative.Contains('\\'))
        {
            throw new UnauthorizedAccessException("A run leaf must be a relative path inside the run.");
        }
        var segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(segment => segment is "." or ".."))
        {
            throw new UnauthorizedAccessException("A run leaf must be a relative path inside the run.");
        }
        var runDirectory = RunDirectory(id);
        var configured = Path.Combine(ResultsRoot, id);
        foreach (var segment in segments)
        {
            configured = Path.Combine(configured, segment);
            if (ResultFileAccess.IsLink(configured))
            {
                throw new UnauthorizedAccessException("A run-owned path may not traverse a symbolic link.");
            }
        }
        var resolved = _resolver.Resolve(StudioRootPaths.NameOfResults, id + "/" + string.Join('/', segments));
        if (!resolved.StartsWith(runDirectory.TrimEnd('/') + "/", StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("A run-owned path escaped its run folder.");
        }
        return resolved;
    }

    public string ManifestPath(string id) => Leaf(id, ManifestName);

    /// <summary>True only for a Studio-owned run folder (sentinel present) with a regular manifest.</summary>
    public bool Exists(string id) => File.Exists(Leaf(id, OwnedSentinel)) && File.Exists(ManifestPath(id));

    public RunManifest Load(string id)
    {
        if (!Exists(id))
        {
            throw new FileNotFoundException("Run does not exist.");
        }
        var path = ManifestPath(id);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > MaxManifestBytes)
        {
            throw new InvalidDataException("Run manifest is too large.");
        }
        var manifest = JsonSerializer.Deserialize<RunManifest>(stream, Json)
                       ?? throw new InvalidDataException("Run manifest is empty.");
        manifest.Events ??= new List<RunEvent>();
        return manifest;
    }

    /// <summary>Creates a brand-new run folder (mkdir fails if anything exists), the sentinel and the manifest.</summary>
    public void Create(RunManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ValidateId(manifest.Id);
        var configured = Path.Combine(ResultsRoot, manifest.Id);
        if (mkdir(configured, Convert.ToUInt32("750", 8)) != 0)
        {
            throw new IOException("A fresh run folder could not be created; an existing folder is never reused.");
        }
        using (new FileStream(Leaf(manifest.Id, OwnedSentinel), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
        }
        WriteAtomic(manifest.Id, manifest);
    }

    /// <summary>Durably replaces a nonterminal manifest. A terminal manifest on disk is never overwritten.</summary>
    public bool Write(RunManifest manifest)
    {
        if (!Exists(manifest.Id) || RunStatus.IsTerminal(Load(manifest.Id).Status))
        {
            return false;
        }
        manifest.UpdatedUtc = DateTimeOffset.UtcNow;
        WriteAtomic(manifest.Id, manifest);
        return true;
    }

    /// <summary>Startup-only read/modify/write; the caller holds the results-root lease and no run is active.</summary>
    public bool TryUpdate(string id, Action<RunManifest> mutate)
    {
        if (!Exists(id))
        {
            return false;
        }
        var manifest = Load(id);
        if (RunStatus.IsTerminal(manifest.Status))
        {
            return false;
        }
        mutate(manifest);
        manifest.UpdatedUtc = DateTimeOffset.UtcNow;
        WriteAtomic(id, manifest);
        return true;
    }

    public IReadOnlyList<RunManifest> List()
    {
        var manifests = new List<RunManifest>();
        foreach (var directory in ResultFileAccess.EnumerateDirectories(ResultsRoot))
        {
            var id = Path.GetFileName(directory);
            if (string.IsNullOrEmpty(id) || id.StartsWith(".", StringComparison.Ordinal))
            {
                continue;
            }
            try
            {
                if (Exists(id))
                {
                    var manifest = Load(id);
                    if (string.Equals(manifest.Id, id, StringComparison.Ordinal))
                    {
                        manifests.Add(manifest);
                    }
                }
            }
            catch (Exception exception) when (exception is JsonException or IOException or InvalidDataException
                                               or UnauthorizedAccessException or ArgumentException
                                               or NotSupportedException)
            {
                // Foreign or malformed folders are not Studio runs.
            }
        }
        return manifests.OrderByDescending(manifest => manifest.CreatedUtc).ToArray();
    }

    public int Reconcile()
    {
        var changed = 0;
        foreach (var manifest in List())
        {
            if (RunStatus.IsTerminal(manifest.Status)) continue;
            if (TryUpdate(manifest.Id, updated =>
            {
                updated.Status = RunStatus.Interrupted;
                updated.Phase = RunStatus.Interrupted;
                updated.FailureCode = FailureCodes.Shutdown;
                updated.FailureReason = FailureCodes.Shutdown;
                updated.CompletedUtc = DateTimeOffset.UtcNow;
                Append(updated, RunStatus.Interrupted, "warning", "run-interrupted");
            }))
            {
                changed++;
            }
        }
        return changed;
    }

    /// <summary>Appends one event to a bounded ring; the oldest events are dropped and counted.</summary>
    public void Append(RunManifest manifest, string phase, string level, string code,
        IReadOnlyDictionary<string, long>? counters = null)
    {
        manifest.LastEventSequence++;
        manifest.Events.Add(new RunEvent(manifest.LastEventSequence, DateTimeOffset.UtcNow,
            phase, level, code, counters ?? new Dictionary<string, long>()));
        var excess = manifest.Events.Count - _maxEvents;
        if (excess > 0)
        {
            manifest.Events.RemoveRange(0, excess);
            manifest.EventsDropped += excess;
        }
    }

    public static void ValidateId(string id)
    {
        if (!RunView.IsValidId(id))
        {
            throw new UnauthorizedAccessException("A run id must be a single folder name beneath the results root.");
        }
    }

    private void WriteAtomic(string id, RunManifest manifest)
    {
        var path = ManifestPath(id);
        var temporary = Leaf(id, ManifestName + "." + Guid.NewGuid().ToString("N") + ".tmp");
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, manifest, Json);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
        FsyncDirectory(Path.GetDirectoryName(path)!);
    }

    private static void FsyncDirectory(string directory)
    {
        const int readOnlyDirectory = 0x10000; // O_RDONLY | O_DIRECTORY on Linux
        var fd = open(directory, readOnlyDirectory);
        if (fd < 0)
        {
            return;
        }
        fsync(fd);
        close(fd);
    }

    public static string NewId() => "run-" + DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
        + "-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)[..12];

    /// <summary>
    /// Values the produced result actually reports. A2 derives symbols from events/trades, so they
    /// are kept as traded symbols with that provenance, never as the effective universe.
    /// </summary>
    public static EffectiveSettings EffectiveFrom(Contract.StudioResultDocument document)
    {
        var configuration = document.Configuration;
        var traded = configuration.Symbols.Value;
        var capital = configuration.StartingCapital.Value;
        return new EffectiveSettings(
            EffectiveSettings.UnknownValue,
            EffectiveSettings.UnknownValue,
            configuration.StartDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? EffectiveSettings.UnknownValue,
            configuration.EndDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? EffectiveSettings.UnknownValue,
            string.IsNullOrWhiteSpace(capital) || capital == "0" ? EffectiveSettings.UnknownValue : capital,
            EffectiveSettings.UnknownValue, EffectiveSettings.UnknownValue, EffectiveSettings.UnknownValue,
            EffectiveSettings.UnknownValue, "result",
            traded == null || traded.Count == 0
                ? EffectiveSettings.UnknownValue
                : string.Join(",", traded.OrderBy(symbol => symbol, StringComparer.Ordinal)),
            traded == null || traded.Count == 0
                ? EffectiveSettings.UnknownValue
                : EffectiveSettings.TradedSymbolsProvenance);
    }
}
