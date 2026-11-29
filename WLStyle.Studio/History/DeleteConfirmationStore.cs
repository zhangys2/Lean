using System.Security.Cryptography;

namespace QuantConnect.WLStyle.Studio.History;

/// <summary>
/// Short-lived, single-use delete confirmations. Kept in memory only: a restart invalidates every
/// token, which is the safe default, while the run list itself needs no persisted state.
/// </summary>
public sealed class DeleteConfirmationStore
{
    private const int MaxTokens = 256;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DeleteConfirmationStore>
        Stores = new(StringComparer.Ordinal);

    private readonly object _gate = new();
    private readonly Dictionary<string, IssuedToken> _tokens = new(StringComparer.Ordinal);

    private sealed record IssuedToken(
        string Id, string CanonicalPath, string Fingerprint, DateTimeOffset ExpiresUtc);

    /// <summary>One independent store per canonical results root; no write to disk.</summary>
    public static DeleteConfirmationStore ForRoot(string canonicalRoot) =>
        Stores.GetOrAdd(canonicalRoot, _ => new DeleteConfirmationStore());

    public DeleteTokenResponse Issue(string id, string canonicalPath, string fingerprint)
    {
        lock (_gate)
        {
            Prune();
            if (_tokens.Count >= MaxTokens)
            {
                var oldest = _tokens.OrderBy(pair => pair.Value.ExpiresUtc).First().Key;
                _tokens.Remove(oldest);
            }
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            var expires = DateTimeOffset.UtcNow.Add(Lifetime);
            _tokens[token] = new IssuedToken(id, canonicalPath, fingerprint, expires);
            return new DeleteTokenResponse(
                id, token, expires,
                "This token confirms deletion of one run. The result files are immutable until this exact run is deleted.");
        }
    }

    /// <summary>Returns null when accepted, otherwise "missing", "expired" or "invalid".</summary>
    public string Validate(string token, string id, string canonicalPath, string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return "missing";
        }
        lock (_gate)
        {
            var normalized = token.Trim();
            if (!_tokens.TryGetValue(normalized, out var issued))
            {
                return "invalid";
            }
            if (issued.ExpiresUtc <= DateTimeOffset.UtcNow)
            {
                _tokens.Remove(normalized);
                return "expired";
            }
            if (!string.Equals(issued.Id, id, StringComparison.Ordinal)
                || !string.Equals(issued.CanonicalPath, canonicalPath, StringComparison.Ordinal)
                || !string.Equals(issued.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                return "invalid";
            }
            // Consume on use: a captured token cannot authorize a second deletion.
            _tokens.Remove(normalized);
            return null;
        }
    }

    private void Prune()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var pair in _tokens.Where(pair => pair.Value.ExpiresUtc <= now).ToArray())
        {
            _tokens.Remove(pair.Key);
        }
    }
}
