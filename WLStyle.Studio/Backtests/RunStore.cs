using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.Security;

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

public sealed record RunEvent(DateTimeOffset AtUtc, string Phase, string Level, string Message);

/// <summary>Immutable-per-phase manifest written into each run folder with atomic replacement.</summary>
public sealed class RunManifest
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
    public string SourceRevision { get; set; } = string.Empty;
    public string SourceHash { get; set; } = string.Empty;
    public string ConfigPath { get; set; } = string.Empty;
    public string StdoutPath { get; set; } = string.Empty;
    public string StderrPath { get; set; } = string.Empty;
    public string ResultId { get; set; } = string.Empty;
    public string FailureReason { get; set; } = string.Empty;
    public int? ExitCode { get; set; }
    public DateTimeOffset CreatedUtc { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; }
    public DateTimeOffset? StartedUtc { get; set; }
    public DateTimeOffset? CompletedUtc { get; set; }
    public List<RunEvent> Events { get; set; } = new();

    public string ResultUrl => string.IsNullOrEmpty(ResultId) ? string.Empty : $"/?result={ResultId}";
}

public sealed record SourceInfo(string Revision, string Hash);

/// <summary>Reads and writes manifests beneath the configured results root only.</summary>
public sealed class RunStore
{
    public const string ManifestName = "manifest.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private readonly RootedPathResolver _resolver;

    public RunStore(RootedPathResolver resolver) => _resolver = resolver;

    public string RunDirectory(string id)
    {
        ValidateId(id);
        return _resolver.Resolve(StudioRootPaths.NameOfResults, id);
    }

    public string ManifestPath(string id) => Path.Combine(RunDirectory(id), ManifestName);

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
        WriteAtomic(ManifestPath(manifest.Id), manifest);
    }

    /// <summary>
    /// Updates a nonterminal manifest. A terminal manifest is immutable: no caller, including a
    /// racing completion task or a late cancellation, may rewrite it.
    /// </summary>
    public bool TryUpdate(string id, Action<RunManifest> mutate)
    {
        var path = ManifestPath(id);
        if (!File.Exists(path))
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
        WriteAtomic(path, manifest);
        return true;
    }

    public IReadOnlyList<RunManifest> List()
    {
        var root = _resolver.Resolve(StudioRootPaths.NameOfResults, ".");
        var manifests = new List<RunManifest>();
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            var id = Path.GetFileName(directory);
            if (string.IsNullOrEmpty(id) || id.StartsWith(".", StringComparison.Ordinal) || !Exists(id))
            {
                continue;
            }
            try
            {
                manifests.Add(Load(id));
            }
            catch (Exception exception) when (exception is JsonException or IOException
                                               or UnauthorizedAccessException or ArgumentException)
            {
                // A malformed foreign folder is not a Studio run; skip it rather than failing the list.
            }
        }
        return manifests.OrderByDescending(manifest => manifest.CreatedUtc).ToArray();
    }

    /// <summary>On restart, nonterminal manifests become terminal "interrupted"; never resumed.</summary>
    public int Reconcile()
    {
        var changed = 0;
        foreach (var manifest in List())
        {
            if (RunStatus.IsTerminal(manifest.Status))
            {
                continue;
            }
            if (TryUpdate(manifest.Id, updated =>
            {
                updated.Status = RunStatus.Interrupted;
                updated.Phase = RunStatus.Interrupted;
                updated.FailureReason = "Reconciled as interrupted after Studio restart.";
                updated.CompletedUtc = DateTimeOffset.UtcNow;
                AppendEvent(updated, new RunEvent(
                    DateTimeOffset.UtcNow, RunStatus.Interrupted, "warning",
                    "Run was not terminal when Studio restarted; it was not resumed."));
            }))
            {
                changed++;
            }
        }
        return changed;
    }

    public static void AppendEvent(RunManifest manifest, RunEvent item, int maxEvents = 200)
    {
        manifest.Events.Add(item);
        while (manifest.Events.Count > maxEvents)
        {
            manifest.Events.RemoveAt(0);
        }
    }

    public static void ValidateId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Contains('/') || id.Contains('\\')
            || id.Contains("..", StringComparison.Ordinal) || id.Contains('\0'))
        {
            throw new UnauthorizedAccessException("A run id must be a single folder name beneath the results root.");
        }
    }

    private static void WriteAtomic(string path, RunManifest manifest)
    {
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(manifest, Json));
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>Source revision/hash are read from the configured checkout, never from a request.</summary>
    public static SourceInfo ReadSourceInfo(string leanCheckout, RootedPathResolver resolver)
    {
        var revision = string.Empty;
        try
        {
            var headPath = resolver.Resolve(StudioRootPaths.NameOfLeanCheckout, ".git/HEAD");
            var head = File.ReadAllText(headPath).Trim();
            if (head.StartsWith("ref:", StringComparison.OrdinalIgnoreCase))
            {
                var refPath = head[4..].Trim();
                var refFile = resolver.Resolve(StudioRootPaths.NameOfLeanCheckout, ".git/" + refPath);
                revision = File.ReadAllText(refFile).Trim();
            }
            else
            {
                revision = head;
            }
            if (revision.Length > 40)
            {
                revision = revision[..40];
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                           or ArgumentException)
        {
            revision = "unavailable";
        }

        var assembly = resolver.Resolve(StudioRootPaths.NameOfLeanCheckout,
            "Launcher/bin/Release/QuantConnect.Algorithm.CSharp.dll");
        string hash = "unavailable";
        if (File.Exists(assembly))
        {
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(assembly);
            hash = "sha256:" + Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
        }
        return new SourceInfo(revision, hash);
    }

    public static string NewId() => "run-" + DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
        + "-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)[..8];
}
