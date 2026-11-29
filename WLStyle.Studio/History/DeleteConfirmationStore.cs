using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace QuantConnect.WLStyle.Studio.History;

/// <summary>
/// Short-lived, single-use delete confirmations. Kept in memory only: a restart invalidates every
/// token, while the run list itself needs no persisted state.
/// </summary>
public sealed class DeleteConfirmationStore
{
    private const int MaxTokens = 256;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);
    private static readonly Regex TokenPattern = new("^[0-9a-f]{64}$", RegexOptions.Compiled);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DeleteConfirmationStore>
        Stores = new(StringComparer.Ordinal);

    private readonly object _gate = new();
    private readonly Dictionary<string, IssuedToken> _tokens = new(StringComparer.Ordinal);

    private sealed record IssuedToken(
        string Id, string CanonicalPath, string Fingerprint, DateTimeOffset ExpiresUtc);

    /// <summary>Deterministic clock seam; only test infrastructure replaces it.</summary>
    internal static Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    public static DeleteConfirmationStore ForRoot(string canonicalRoot) =>
        Stores.GetOrAdd(canonicalRoot, _ => new DeleteConfirmationStore());

    public DeleteTokenResponse Issue(string id, string canonicalPath, string fingerprint)
    {
        lock (_gate)
        {
            Prune();
            if (_tokens.Count >= MaxTokens)
            {
                _tokens.Remove(_tokens.OrderBy(pair => pair.Value.ExpiresUtc).First().Key);
            }
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            var expires = Clock().Add(Lifetime);
            _tokens[token] = new IssuedToken(id, canonicalPath, fingerprint, expires);
            return new DeleteTokenResponse(
                id, token, expires,
                "This token confirms deletion of one run. The result files are immutable until this exact run is deleted.");
        }
    }

    /// <summary>
    /// Non-consuming check. Returns null when valid, otherwise "format", "missing", "invalid",
    /// "expired" or "changed" (the token exists but the run no longer matches it).
    /// </summary>
    public string Check(string token, string id, string canonicalPath, string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return "missing";
        }
        if (!TokenPattern.IsMatch(token))
        {
            return "format";
        }
        lock (_gate)
        {
            if (!_tokens.TryGetValue(token, out var issued))
            {
                return "invalid";
            }
            if (issued.ExpiresUtc <= Clock())
            {
                return "expired";
            }
            if (!string.Equals(issued.Id, id, StringComparison.Ordinal)
                || !string.Equals(issued.CanonicalPath, canonicalPath, StringComparison.Ordinal)
                || !string.Equals(issued.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                return "changed";
            }
            return null;
        }
    }

    /// <summary>Single-use consumption, called only while the per-run delete lock is held.</summary>
    public bool Consume(string token)
    {
        lock (_gate)
        {
            return _tokens.Remove(token);
        }
    }

    /// <summary>Retires every outstanding confirmation for a run that has left the results root.</summary>
    public void InvalidateRun(string id, string canonicalPath)
    {
        lock (_gate)
        {
            foreach (var pair in _tokens.Where(pair => string.Equals(pair.Value.Id, id, StringComparison.Ordinal)
                                                      && string.Equals(pair.Value.CanonicalPath, canonicalPath,
                                                          StringComparison.Ordinal)).ToArray())
            {
                _tokens.Remove(pair.Key);
            }
        }
    }

    private void Prune()
    {
        var now = Clock();
        foreach (var pair in _tokens.Where(pair => pair.Value.ExpiresUtc <= now).ToArray())
        {
            _tokens.Remove(pair.Key);
        }
    }
}
