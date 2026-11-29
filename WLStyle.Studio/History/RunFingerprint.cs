using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using QuantConnect.WLStyle.Studio.ResultImport;

namespace QuantConnect.WLStyle.Studio.History;

/// <summary>
/// Identity of a whole run inventory: sorted relative names, types, sizes and mtimes plus the
/// primary artifact hash. Any addition, removal, rewrite or link inside the run invalidates it.
/// The inventory is bounded and inspected without following links.
/// </summary>
public static class RunFingerprint
{
    public static string Capture(
        string runDirectory, string canonicalRoot, IConfiguration configuration)
    {
        var limit = ResultImportOptions.From(configuration).MaxResultJsonBytes;
        var entries = new List<string>();
        Walk(runDirectory, string.Empty, 0, entries);
        entries.Sort(StringComparer.Ordinal);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(hash, "v1\n");
        foreach (var entry in entries)
        {
            Append(hash, entry + "\n");
        }
        var primary = Directory.EnumerateFiles(runDirectory, "*", SearchOption.TopDirectoryOnly)
            .Where(path => !ResultFileAccess.IsLink(path))
            .OrderBy(path => path, StringComparer.Ordinal)
            .FirstOrDefault(path =>
                Path.GetFileName(path).Equals("result.json", StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(path).Equals("summary.json", StringComparison.OrdinalIgnoreCase));
        Append(hash, "artifact:" + (primary == null
            ? "unavailable"
            : HistoryArtifactHash.ComputeFileHash(primary, canonicalRoot, limit) ?? "unavailable"));
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static void Walk(string directory, string relative, int depth, List<string> entries)
    {
        if (depth > HistoryBounds.MaxFingerprintDepth || entries.Count > HistoryBounds.MaxFingerprintEntries)
        {
            throw new ResultImportException("Run inventory exceeds the fingerprint budget.");
        }
        foreach (var path in Directory.EnumerateFileSystemEntries(directory)
                     .OrderBy(value => value, StringComparer.Ordinal))
        {
            var link = new FileInfo(path).LinkTarget ?? new DirectoryInfo(path).LinkTarget;
            if (link != null)
            {
                throw new UnauthorizedAccessException("A symlink in a run invalidates its identity.");
            }
            var name = string.IsNullOrEmpty(relative)
                ? Path.GetFileName(path)
                : relative + "/" + Path.GetFileName(path);
            if (name.Length > 256)
            {
                throw new ResultImportException("Run inventory entry name is too long.");
            }
            var info = new FileInfo(path);
            if (Directory.Exists(path))
            {
                entries.Add(name + "|dir|0|0");
                Walk(path, name, depth + 1, entries);
            }
            else
            {
                entries.Add(name + "|file|" + info.Length.ToString(CultureInfo.InvariantCulture)
                            + "|" + info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture));
            }
        }
    }

    private static void Append(IncrementalHash hash, string text) =>
        hash.AppendData(Encoding.UTF8.GetBytes(text));
}
