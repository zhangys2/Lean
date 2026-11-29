using System.Collections;

namespace QuantConnect.WLStyle.Studio.ResultImport;

/// <summary>
/// Dictionary that keeps every source key verbatim. A normalized lookup first tries an exact
/// case match; otherwise it is accepted only if exactly one key matches case-insensitively.
/// When two source keys differ only by case, both raw entries survive and the normalized key
/// is reported as ambiguous instead of silently choosing one.
/// </summary>
public sealed class VerbatimMetricDictionary<T> : IReadOnlyDictionary<string, T>
{
    private readonly Dictionary<string, T> _raw;

    public VerbatimMetricDictionary(IEnumerable<KeyValuePair<string, T>> entries)
    {
        _raw = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            _raw[entry.Key] = entry.Value;
        }

        AmbiguousKeys = _raw.Keys
            .GroupBy(key => key, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Normalized keys that have more than one raw spelling in the source.</summary>
    public IReadOnlySet<string> AmbiguousKeys { get; }

    /// <summary>Source keys, exactly as written by the producer.</summary>
    public IReadOnlyCollection<string> RawKeys => _raw.Keys;

    public T this[string key] => TryGetValue(key, out var value)
        ? value
        : throw new KeyNotFoundException($"No unambiguous value for key '{key}'.");

    public IEnumerable<string> Keys => _raw.Keys;

    public IEnumerable<T> Values => _raw.Values;

    public int Count => _raw.Count;

    public bool ContainsKey(string key) => TryGetValue(key, out _);

    public bool TryGetValue(string key, out T value)
    {
        if (_raw.TryGetValue(key, out value))
        {
            return true;
        }

        var matches = _raw.Where(pair => string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1)
        {
            value = default;
            return false;
        }

        value = matches[0].Value;
        return true;
    }

    public IEnumerator<KeyValuePair<string, T>> GetEnumerator() => _raw.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
