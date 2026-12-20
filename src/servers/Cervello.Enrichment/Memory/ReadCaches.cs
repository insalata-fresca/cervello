namespace Cervello.Enrichment.Memory;

/// <summary>A small thread-safe least-recently-used map. Values are shared and must be read-only.</summary>
internal sealed class LruCache<TKey, TValue> where TKey : notnull
{
    private readonly int _capacity;
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> _map = new();
    private readonly LinkedList<(TKey Key, TValue Value)> _order = new();
    private readonly object _gate = new();

    public LruCache(int capacity) { ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1); _capacity = capacity; }

    public bool TryGet(TKey key, out TValue value)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var node)) { _order.Remove(node); _order.AddFirst(node); value = node.Value.Value; return true; }
        }
        value = default!;
        return false;
    }

    public void Set(TKey key, TValue value)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var old)) { _order.Remove(old); _map.Remove(key); }
            _map[key] = _order.AddFirst((key, value));
            while (_map.Count > _capacity) { var last = _order.Last!; _order.RemoveLast(); _map.Remove(last.Value.Key); }
        }
    }

    public int Count { get { lock (_gate) return _map.Count; } }
}

/// <summary>
/// The read caches of one database. The ledger is append-only, so everything that does not depend on the question date is a pure function of the
/// revision: one <see cref="ReadBase"/> per revision (seconds to load on a real chart), and the small per-date views derived from it in memory.
/// </summary>
internal sealed class ReadCaches
{
    internal const int BaseCapacity = 3;
    internal const int ViewCapacity = 32;
    public LruCache<long, ReadBase> Bases { get; } = new(BaseCapacity);
    public LruCache<(long Revision, DateOnly X), ReadModel> Views { get; } = new(ViewCapacity);
}
