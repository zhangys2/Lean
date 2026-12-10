using Contract = WLStyle.Studio.Contracts;

namespace QuantConnect.WLStyle.Studio.ResultImport;

/// <summary>
/// Bounded per-result cache of imported documents, so a paged read of one result imports its
/// artifacts once instead of once per page. An entry is valid only while the fingerprint of the
/// files that produced it is unchanged, and only a fully imported document is ever stored.
/// </summary>
internal sealed class ResultDocumentCache
{
    /// <summary>Two entries cover one page's interleaved sections without holding more than that.</summary>
    public const int DefaultCapacity = 2;
    private const int DefaultGates = 16;

    private sealed class Entry
    {
        public string Fingerprint;
        public Contract.StudioResultDocument Document;
        public LinkedListNode<string> Node;
    }

    private readonly int _capacity;
    private readonly object _sync = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _order = new();
    private readonly object[] _gates;

    public ResultDocumentCache(int capacity = DefaultCapacity, int gates = DefaultGates)
    {
        _capacity = Math.Max(1, capacity);
        _gates = new object[Math.Max(1, gates)];
        for (var index = 0; index < _gates.Length; index++)
        {
            _gates[index] = new object();
        }
    }

    /// <summary>
    /// The import lock for one result id. Misses on the same id queue on this object so a burst of
    /// page reads imports once; unrelated ids only share a gate, not their work.
    /// </summary>
    public object Gate(string id) =>
        _gates[(uint)StringComparer.Ordinal.GetHashCode(id) % (uint)_gates.Length];

    /// <summary>The cached document, or null when absent or produced from other file contents.</summary>
    public Contract.StudioResultDocument Get(string id, string fingerprint)
    {
        lock (_sync)
        {
            if (!_entries.TryGetValue(id, out var entry)
                || !string.Equals(entry.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                return null;
            }
            _order.Remove(entry.Node);
            _order.AddFirst(entry.Node);
            return entry.Document;
        }
    }

    /// <summary>Stores a completely imported document and evicts the least recently used entry.</summary>
    public void Set(string id, string fingerprint, Contract.StudioResultDocument document)
    {
        if (document == null)
        {
            return;
        }
        lock (_sync)
        {
            if (_entries.TryGetValue(id, out var existing))
            {
                _order.Remove(existing.Node);
                _entries.Remove(id);
            }
            _entries[id] = new Entry
            {
                Fingerprint = fingerprint,
                Document = document,
                Node = _order.AddFirst(id)
            };
            while (_entries.Count > _capacity)
            {
                var oldest = _order.Last;
                _order.RemoveLast();
                _entries.Remove(oldest.Value);
            }
        }
    }
}
