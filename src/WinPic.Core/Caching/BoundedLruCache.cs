namespace WinPic.Core.Caching;

/// <summary>
/// Thread-safe, byte-budgeted LRU cache designed for L1 in-memory thumbnails and pre-decoded viewer images.
/// </summary>
public sealed class BoundedLruCache<TKey, TValue> : IDisposable where TKey : notnull
{
    private sealed class CacheNode
    {
        public required TKey Key { get; init; }
        public required TValue Value { get; set; }
        public long SizeBytes { get; set; }
    }

    private readonly long _maxBytes;
    private readonly Action<TValue>? _onEvict;
    private readonly Dictionary<TKey, LinkedListNode<CacheNode>> _map = new();
    private readonly LinkedList<CacheNode> _lru = new();
    private readonly Lock _lock = new();
    private long _currentBytes;
    private bool _disposed;

    public BoundedLruCache(long maxBytes, Action<TValue>? onEvict = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        _maxBytes = maxBytes;
        _onEvict = onEvict;
    }

    public long CurrentBytes
    {
        get
        {
            lock (_lock) return _currentBytes;
        }
    }

    public int Count
    {
        get
        {
            lock (_lock) return _map.Count;
        }
    }

    public bool TryGet(TKey key, out TValue value)
    {
        lock (_lock)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                value = node.Value.Value;
                return true;
            }
        }

        value = default!;
        return false;
    }

    public void Set(TKey key, TValue value, long sizeBytes)
    {
        sizeBytes = Math.Max(1, sizeBytes);
        List<TValue>? evicted = null;

        lock (_lock)
        {
            if (_disposed) return;

            if (_map.TryGetValue(key, out var existing))
            {
                _currentBytes -= existing.Value.SizeBytes;
                var oldVal = existing.Value.Value;
                existing.Value.Value = value;
                existing.Value.SizeBytes = sizeBytes;
                _currentBytes += sizeBytes;
                _lru.Remove(existing);
                _lru.AddFirst(existing);
                if (!ReferenceEquals(oldVal, value) && _onEvict is not null)
                {
                    evicted ??= [];
                    evicted.Add(oldVal);
                }
            }
            else
            {
                var node = new LinkedListNode<CacheNode>(new CacheNode
                {
                    Key = key,
                    Value = value,
                    SizeBytes = sizeBytes
                });
                _map[key] = node;
                _lru.AddFirst(node);
                _currentBytes += sizeBytes;
            }

            while (_currentBytes > _maxBytes && _lru.Last is { } tail)
            {
                _lru.RemoveLast();
                _map.Remove(tail.Value.Key);
                _currentBytes -= tail.Value.SizeBytes;
                if (_onEvict is not null)
                {
                    evicted ??= [];
                    evicted.Add(tail.Value.Value);
                }
            }
        }

        if (evicted is not null)
        {
            foreach (var item in evicted)
            {
                _onEvict?.Invoke(item);
            }
        }
    }

    public bool Remove(TKey key)
    {
        TValue? removedValue = default;
        bool found;

        lock (_lock)
        {
            found = _map.TryGetValue(key, out var node);
            if (found && node is not null)
            {
                _lru.Remove(node);
                _map.Remove(key);
                _currentBytes -= node.Value.SizeBytes;
                removedValue = node.Value.Value;
            }
        }

        if (found && _onEvict is not null && removedValue is not null)
        {
            _onEvict(removedValue);
        }

        return found;
    }

    public void Clear()
    {
        List<TValue>? evicted = null;

        lock (_lock)
        {
            if (_onEvict is not null)
            {
                evicted = new List<TValue>(_map.Count);
                foreach (var node in _lru)
                {
                    evicted.Add(node.Value);
                }
            }

            _map.Clear();
            _lru.Clear();
            _currentBytes = 0;
        }

        if (evicted is not null)
        {
            foreach (var item in evicted)
            {
                _onEvict?.Invoke(item);
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }

        Clear();
    }
}
