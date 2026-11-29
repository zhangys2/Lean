using System.Globalization;
using System.Security.Cryptography;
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

    public static bool IsTerminal(string status) => status is Completed or Failed or Cancelled or Interrupted;
}

/// <summary>Safe, allowlisted browser diagnostics. No raw stdout, stderr or exception text.</summary>
public static class FailureCodes
{
    public const string None = "none";
    public const string LaunchFailed = "launch-failed";
    public const string ConfigFailed = "config-failed";
    public const string Timeout = "timeout";
    public const string Cancelled = "cancelled";
    public const string EngineError = "engine-error";
    public const string ResultMissing = "result-missing";
    public const string Shutdown = "shutdown";
    public const string UnknownError = "unknown-error";
}

public sealed record RunEvent(
    long Sequence, DateTimeOffset AtUtc, string Phase, string Level, string Code,
    IReadOnlyDictionary<string, long> Counters);

public sealed record RequestedSettings(
    string[] Symbols, string Resolution, string Start, string End, string Cash,
    string Margin, string Sizer, string Commission, string Slippage,
    Dictionary<string, string> Parameters);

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
    public DateTimeOffset CreatedUtc { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; }
    public DateTimeOffset? StartedUtc { get; set; }
    public DateTimeOffset? CompletedUtc { get; set; }
    public List<RunEvent> Events { get; set; } = new();

    public string ResultUrl => string.IsNullOrEmpty(ResultId) ? string.Empty : $"/?result={ResultId}";
}

/// <summary>Reads and writes manifests beneath the configured results root only, leaf by leaf.</summary>
public sealed class RunStore
{
    public const string ManifestName = "manifest.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private readonly RootedPathResolver _resolver;
    private readonly string _resultsRoot;

    public RunStore(StudioRootPaths roots, RootedPathResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(roots);
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        // A1's hardened resolver rejects "." and excludes the root itself. Enumerate the
        // canonical root directly (as A2 does) and resolve each child name through the resolver.
        _resultsRoot = RootedPathResolver.Canonicalize(roots.Results);
    }

    public string RunDirectory(string id)
    {
        ValidateId(id);
        return _resolver.Resolve(StudioRootPaths.NameOfResults, id);
    }

    /// <summary>Every leaf is resolved through A1's resolver, never joined directly onto a run path.</summary>
    public string Leaf(string id, string relative)
    {
        ValidateId(id);
        if (string.IsNullOrWhiteSpace(relative) || relative.Contains("..", StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("A run leaf must be a relative path inside the run.");
        }
        return _resolver.Resolve(StudioRootPaths.NameOfResults, id + "/" + relative);
    }

    public string ManifestPath(string id) => Leaf(id, ManifestName);

    public bool Exists(string id) => File.Exists(ManifestPath(id));

    public RunManifest Load(string id)
    {
        var path = ManifestPath(id);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Run '{id}' does not exist.");
        }
        return JsonSerializer.Deserialize<RunManifest>(File.ReadAllText(path), Json)
               ?? throw new InvalidDataException($"Run manifest '{id}' is empty.");
    }

    public void Create(RunManifest manifest)
    {
        ValidateId(manifest.Id);
        var directory = RunDirectory(manifest.Id);
        Directory.CreateDirectory(directory);
        // Fail on collision: a run folder is created exactly once and never reused.
        using var sentinel = new FileStream(Leaf(manifest.Id, ".run-owned"), FileMode.CreateNew, FileAccess.Write);
        WriteAtomic(manifest.Id, manifest);
    }

    public bool TryUpdate(string id, Action<RunManifest> mutate)
    {
        var path = ManifestPath(id);
        if (!File.Exists(path) || IsLink(path))
        {
            return false;
        }
        var manifest = JsonSerializer.Deserialize<RunManifest>(File.ReadAllText(path), Json);
        if (manifest == null || RunStatus.IsTerminal(manifest.Status))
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
                if (!Exists(id))
                {
                    continue;
                }
                manifests.Add(Load(id));
            }
            catch (Exception exception) when (exception is JsonException or IOException
                                               or UnauthorizedAccessException or ArgumentException)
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

    public static void Append(RunManifest manifest, string phase, string level, string code,
        IReadOnlyDictionary<string, long>? counters = null)
    {
        manifest.LastEventSequence++;
        manifest.Events.Add(new RunEvent(manifest.LastEventSequence, DateTimeOffset.UtcNow,
            phase, level, code, counters ?? new Dictionary<string, long>()));
    }

    public static void ValidateId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Contains('/') || id.Contains('\\')
            || id.Contains("..", StringComparison.Ordinal) || id.Contains('\0'))
        {
            throw new UnauthorizedAccessException("A run id must be a single folder name beneath the results root.");
        }
    }

    private static bool IsLink(string path)
    {
        try
        {
            return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    private void WriteAtomic(string id, RunManifest manifest)
    {
        var path = ManifestPath(id);
        if (IsLink(path))
        {
            throw new UnauthorizedAccessException("A run manifest may not be a symbolic link.");
        }
        var temporary = Leaf(id, ManifestName + "." + Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllText(temporary, JsonSerializer.Serialize(manifest, Json));
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>Binary digest is of the exact configured build; source provenance is not implied.</summary>
    public static (string Digest, string Revision) ReadBuildIdentity(string buildPath)
    {
        if (!File.Exists(buildPath))
        {
            return ("unavailable", "unavailable");
        }
        using var sha = SHA256.Create();
        using var stream = File.OpenRead(buildPath);
        return ("sha256:" + Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant(),
            "unavailable");
    }

    public static string NewId() => "run-" + DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
        + "-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)[..8];

    public static EffectiveSettings EffectiveFrom(Contract.StudioResultDocument document)
    {
        var configuration = document.Configuration;
        var symbols = configuration.Symbols.Value;
        var capital = configuration.StartingCapital.Value;
        var effective = new EffectiveSettings(
            symbols == null ? "unknown" : string.Join(",", symbols.OrderBy(symbol => symbol, StringComparer.Ordinal)),
            "unknown",
            configuration.StartDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "unknown",
            configuration.EndDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "unknown",
            string.IsNullOrWhiteSpace(capital) || capital == "0" ? "unknown" : capital,
            "unknown", "unknown", "unknown", "unknown", "result");
        return effective;
    }
}
