using System.Security.Cryptography;

namespace WLStyle.Studio.Editor;

/// <summary>
/// Hash of the exact bytes on disk. This is the revision reported with a compile
/// result and used for optimistic-concurrency checks on save.
/// </summary>
public static class SourceHash
{
    public static string Compute(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static bool Matches(string expected, string actual) =>
        string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);
}
