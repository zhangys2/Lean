using System.Globalization;
using System.Security.Cryptography;
using QuantConnect.WLStyle.Studio.Configuration;
using QuantConnect.WLStyle.Studio.ResultImport;
using QuantConnect.WLStyle.Studio.Security;
using Contract = WLStyle.Studio.Contracts;

namespace QuantConnect.WLStyle.Studio.History;

/// <summary>
/// Immutable identity of one imported result artifact. This is an artifact hash, not a strategy
/// source revision: imported runs have no recorded source hash, and that absence is reported
/// separately rather than being silently replaced by this value.
/// </summary>
public static class HistoryArtifactHash
{
    public const string NotRecorded = "not recorded by source";
    public const string ArtifactUnavailable = "result artifact hash unavailable";

    public static string Compute(
        StudioRootPaths roots, string id, Contract.StudioResultDocument document,
        long byteLimit = ResultImportOptions.DefaultMaxResultJsonBytes) =>
        Compute(roots, id, document.Artifacts, byteLimit);

    public static string Compute(
        StudioRootPaths roots, string id, IReadOnlyList<Contract.ArtifactReference> artifacts,
        long byteLimit = ResultImportOptions.DefaultMaxResultJsonBytes)
    {
        var artifact = artifacts.FirstOrDefault(item => item.Kind == "result-json")
                       ?? artifacts.FirstOrDefault(item => item.Kind == "result-summary");
        if (artifact == null || artifact.Availability != "available"
                             || string.IsNullOrWhiteSpace(artifact.Path))
        {
            return null;
        }

        // A2 stores result-relative names. A single file name keeps this helper from ever being
        // steered into a nested path by a source artifact.
        var name = Path.GetFileName(artifact.Path.Replace('\\', '/'));
        if (string.IsNullOrEmpty(name) || name != artifact.Path.Replace('\\', '/'))
        {
            return null;
        }

        var canonicalRoot = RootedPathResolver.Canonicalize(roots.Results);
        return ComputeFileHash(Path.Combine(canonicalRoot, id, name), canonicalRoot, byteLimit);
    }

    public static string ComputeFileHash(string path, string canonicalRoot, long byteLimit)
    {
        if (ResultFileAccess.IsLink(path))
        {
            return null;
        }
        try
        {
            using var stream = ResultFileAccess.OpenRead(path, canonicalRoot);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[16 * 1024];
            var remaining = byteLimit;
            while (remaining > 0)
            {
                var wanted = (int)Math.Min(buffer.Length, remaining);
                var read = stream.Read(buffer, 0, wanted);
                if (read == 0)
                {
                    break;
                }
                hash.AppendData(buffer, 0, read);
                remaining -= read;
            }
            if (remaining <= 0 && stream.ReadByte() != -1)
            {
                // Oversized sources are not hashed after a truncated read: that would misreport
                // identity. The importer's own size limit already marks the section unavailable.
                return null;
            }
            return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException
                                          or IOException
                                          or ArgumentException)
        {
            return null;
        }
    }

    public static string Format(decimal? value) =>
        value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
}
