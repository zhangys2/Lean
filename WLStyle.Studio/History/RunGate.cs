namespace QuantConnect.WLStyle.Studio.History;

/// <summary>
/// One live gate per canonical run path. Acquisition and release both happen under a single
/// map lock, an entry exists exactly while its holder holds it, and only that holder can remove
/// it, so two gates for the same run can never be live at once. Non-blocking: a busy run is a
/// conflict, not a queue.
/// </summary>
internal static class RunGate
{
    private static readonly object Sync = new();
    private static readonly Dictionary<string, Lease> Held = new(StringComparer.Ordinal);

    /// <summary>Returns null when another request already holds this run.</summary>
    public static Lease TryAcquire(string canonicalRunPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(canonicalRunPath);
        lock (Sync)
        {
            if (Held.ContainsKey(canonicalRunPath))
            {
                return null;
            }
            var lease = new Lease(canonicalRunPath);
            Held.Add(canonicalRunPath, lease);
            return lease;
        }
    }

    internal static bool IsHeld(string canonicalRunPath)
    {
        lock (Sync)
        {
            return Held.ContainsKey(canonicalRunPath);
        }
    }

    internal sealed class Lease : IDisposable
    {
        private bool _released;

        public Lease(string key) => Key = key;

        public string Key { get; }

        /// <summary>Idempotent. A stale or repeated release never removes another holder's entry.</summary>
        public void Dispose()
        {
            lock (Sync)
            {
                if (_released)
                {
                    return;
                }
                _released = true;
                if (Held.TryGetValue(Key, out var current) && ReferenceEquals(current, this))
                {
                    Held.Remove(Key);
                }
            }
        }
    }
}
