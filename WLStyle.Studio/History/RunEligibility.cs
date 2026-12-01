using System.Text.Json;
using QuantConnect.WLStyle.Studio.ResultImport;

namespace QuantConnect.WLStyle.Studio.History;

/// <summary>Why a results-root child may (or may not) be offered for deletion.</summary>
internal sealed record EligibilityVerdict(bool Eligible, string Kind, int Status, string Code, string Reason)
{
    public static EligibilityVerdict Owned() => new(true, "owned", 200, null, null);
    public static EligibilityVerdict Imported() => new(true, "imported", 200, null, null);
    public static EligibilityVerdict NotARun(string reason) => new(false, null, 404, "not-a-run", reason);
    public static EligibilityVerdict Active(string reason) => new(false, null, 409, "run-active", reason);

    public DeleteRefusedException ToException() => new(Status, Code, Reason);
}

/// <summary>
/// Positive run eligibility. Only two kinds of folder are runs a user may delete:
/// <list type="bullet">
/// <item>a P5-B owned run: an empty regular <c>.run-owned</c> sentinel plus a regular
/// <c>manifest.json</c> whose <c>id</c> is the folder name and whose <c>status</c> is terminal
/// (completed, failed, cancelled or interrupted, as in P5-B's <c>RunStatus.IsTerminal</c>);</item>
/// <item>a folder without a sentinel that A2's importer reads as a <c>Completed</c> Lean result.</item>
/// </list>
/// Everything else in the results root is not a run. That includes hidden names (any child
/// whose name starts with <c>.</c>), <c>.studio-trash</c>, and the P5-B results-root lease file
/// <c>.studio-runner.lock</c>. History never lists, compares, fingerprints or deletes those
/// entries. An owned folder whose manifest is missing, invalid or non-terminal is treated as
/// active (fail closed): P5-B creates the sentinel before the first manifest.
/// </summary>
internal static class RunEligibility
{
    public const string OwnedSentinel = ".run-owned";
    public const string ManifestName = "manifest.json";
    /// <summary>Same name as P5-B <c>ResultsRootLease.LockFileName</c>; kept here so History does not reference Backtests.</summary>
    public const string RunnerLockFileName = ".studio-runner.lock";
    public const long MaxManifestBytes = 4 * 1024 * 1024;

    /// <summary>Matches P5-B <c>RunStatus.IsTerminal</c> exactly (ordinal, lowercase).</summary>
    private static readonly HashSet<string> OwnedTerminal = new(StringComparer.Ordinal)
    {
        "completed", "failed", "cancelled", "interrupted"
    };

    /// <summary>Lean statuses written while an algorithm is still running or not yet started.</summary>
    private static readonly HashSet<string> ImportedInProgress = new(StringComparer.OrdinalIgnoreCase)
    {
        "Running", "InQueue", "Initializing", "LoggingIn", "History", "NotStarted", "Preparing"
    };

    /// <summary>
    /// Results-root children History must never treat as runs: empty names, every <c>.</c>-prefixed
    /// name (trash, the runner lock, hidden folders), and the explicit runner lock constant.
    /// </summary>
    public static bool IsReservedName(string id) =>
        string.IsNullOrEmpty(id)
        || id.StartsWith('.')
        || string.Equals(id, RunnerLockFileName, StringComparison.Ordinal);

    /// <summary>Evaluates an already opened run directory. Reads only the sentinel and manifest.</summary>
    public static EligibilityVerdict Evaluate(Fd run, string id, ResultImporter importer)
    {
        if (IsReservedName(id))
        {
            return EligibilityVerdict.NotARun("hidden and reserved folders are not runs");
        }
        var owned = ReadOwnership(run, id);
        if (owned != null)
        {
            return owned;
        }
        if (!importer.TryImport(id, out var document) || document == null)
        {
            return EligibilityVerdict.NotARun("the folder is not an importable Lean result");
        }
        var status = document.Run.Status ?? string.Empty;
        if (string.Equals(status, "Completed", StringComparison.Ordinal))
        {
            return EligibilityVerdict.Imported();
        }
        return status.Length == 0 || ImportedInProgress.Contains(status)
            ? EligibilityVerdict.Active("the imported result is not completed")
            : EligibilityVerdict.NotARun("only completed imported results can be deleted");
    }

    /// <summary>Null when the folder has no sentinel; otherwise the owned-run verdict.</summary>
    internal static EligibilityVerdict ReadOwnership(Fd run, string id)
    {
        FsStat sentinel;
        try
        {
            sentinel = NativeRunFs.StatAt(run, OwnedSentinel);
        }
        catch (NativeFsException exception) when (exception.Errno == NativeRunFs.ENOENT)
        {
            return null;
        }
        if (!sentinel.IsRegular)
        {
            return EligibilityVerdict.Active("the ownership sentinel is not a regular file");
        }

        FsStat manifest;
        try
        {
            manifest = NativeRunFs.StatAt(run, ManifestName);
        }
        catch (NativeFsException exception) when (exception.Errno == NativeRunFs.ENOENT)
        {
            return EligibilityVerdict.Active("an owned run has no manifest yet");
        }
        if (!manifest.IsRegular)
        {
            return EligibilityVerdict.Active("the run manifest is not a regular file");
        }
        if ((long)manifest.Size > MaxManifestBytes)
        {
            return EligibilityVerdict.Active("the run manifest exceeds its size budget");
        }

        string status;
        string manifestId;
        try
        {
            using var fd = NativeRunFs.OpenFileAt(run, ManifestName);
            if (!NativeRunFs.Stat(fd).SameObject(manifest))
            {
                return EligibilityVerdict.Active("the run manifest changed while it was read");
            }
            using var stream = NativeRunFs.ReadStream(fd);
            using var document = JsonDocument.Parse(new BoundedCopy(stream, MaxManifestBytes).Read(),
                new JsonDocumentOptions { MaxDepth = 64 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return EligibilityVerdict.Active("the run manifest is not an object");
            }
            status = ReadString(document.RootElement, "status");
            manifestId = ReadString(document.RootElement, "id");
        }
        catch (Exception exception) when (exception is JsonException or IOException or InvalidDataException)
        {
            return EligibilityVerdict.Active("the run manifest is unreadable");
        }
        if (!string.Equals(manifestId, id, StringComparison.Ordinal))
        {
            return EligibilityVerdict.Active("the run manifest belongs to another run");
        }
        return status != null && OwnedTerminal.Contains(status)
            ? EligibilityVerdict.Owned()
            : EligibilityVerdict.Active("the run manifest is not terminal");
    }

    /// <summary>P5-B writes web (camelCase) JSON; read it the same case-insensitive way.</summary>
    private static string ReadString(JsonElement root, string name)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
            }
        }
        return null;
    }

    private sealed class BoundedCopy
    {
        private readonly Stream _source;
        private readonly long _limit;

        public BoundedCopy(Stream source, long limit)
        {
            _source = source;
            _limit = limit;
        }

        public byte[] Read()
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = _source.Read(chunk, 0, chunk.Length)) > 0)
            {
                if (buffer.Length + read > _limit)
                {
                    throw new InvalidDataException("The run manifest exceeds its size budget.");
                }
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }
    }
}
