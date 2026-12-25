namespace BraidDB.Internal.Storage.Paged;

internal sealed class PagedCacheFullException : InvalidOperationException
{
    public PagedCacheFullException(string message) : base(message)
    {
    }
}

/// <summary>Bounded LRU page cache with pinning; single-threaded under its owning pager's lock.</summary>
internal sealed class PagedPageCache
{
    private readonly int _capacityPages;
    private readonly Dictionary<long, Entry> _entries = new();
    private readonly LinkedList<Entry> _lru = new();
    private readonly Action<long, byte[]> _writeBack;
    private long _hits;
    private long _misses;
    private long _evictions;

    public PagedPageCache(int capacityPages, Action<long, byte[]> writeBack)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacityPages, 1);
        _capacityPages = capacityPages;
        _writeBack = writeBack;
    }

    public int CapacityPages => _capacityPages;
    public int Count => _entries.Count;
    public int DirtyCount => _entries.Values.Count(entry => entry.Dirty);
    public int PinnedCount => _entries.Values.Count(entry => entry.PinCount > 0);
    public long Hits => _hits;
    public long Misses => _misses;
    public long Evictions => _evictions;

    public bool Contains(long pageId) => _entries.ContainsKey(pageId);

    public bool TryGet(long pageId, out byte[] page)
    {
        if (_entries.TryGetValue(pageId, out var entry))
        {
            _hits++;
            Touch(entry);
            page = entry.Data;
            return true;
        }

        _misses++;
        page = [];
        return false;
    }

    public void Add(long pageId, byte[] data, bool dirty)
    {
        if (data.Length != PagedStorageFormat.PageSize) throw new ArgumentException("Page data must be page-sized.", nameof(data));
        if (_entries.ContainsKey(pageId))
            throw new InvalidOperationException($"Page {pageId} is already cached.");
        while (_entries.Count >= _capacityPages) EvictOne();
        var entry = new Entry(pageId, data, dirty);
        entry.Node = _lru.AddLast(entry);
        _entries.Add(pageId, entry);
    }

    public void MarkDirty(long pageId)
    {
        if (_entries.TryGetValue(pageId, out var entry)) entry.Dirty = true;
    }

    public void Pin(long pageId)
    {
        if (!_entries.TryGetValue(pageId, out var entry))
            throw new InvalidOperationException($"Page {pageId} is not cached.");
        entry.PinCount++;
        Touch(entry);
    }

    public void Unpin(long pageId)
    {
        if (_entries.TryGetValue(pageId, out var entry) && entry.PinCount > 0) entry.PinCount--;
    }

    public IReadOnlyList<(long PageId, byte[] Data)> DirtyPages()
    {
        var list = new List<(long, byte[])>(_entries.Count);
        foreach (var pair in _entries)
            if (pair.Value.Dirty) list.Add((pair.Key, pair.Value.Data));
        return list;
    }

    public void MarkClean(long pageId)
    {
        if (_entries.TryGetValue(pageId, out var entry)) entry.Dirty = false;
    }

    public void Remove(long pageId)
    {
        if (!_entries.Remove(pageId, out var entry)) return;
        if (entry.Node is not null) _lru.Remove(entry.Node);
    }

    public bool TryPeek(long pageId, out byte[] page)
    {
        if (_entries.TryGetValue(pageId, out var entry))
        {
            page = entry.Data;
            return true;
        }

        page = [];
        return false;
    }

    public void Clear()
    {
        _entries.Clear();
        _lru.Clear();
    }

    private void EvictOne()
    {
        var node = _lru.First;
        while (node is not null && node.Value.PinCount > 0) node = node.Next;
        if (node is null)
            throw new PagedCacheFullException($"Page cache capacity {_capacityPages} is fully pinned; unpin pages before loading more.");
        var entry = node.Value;
        _lru.Remove(node);
        _entries.Remove(entry.PageId);
        _evictions++;
        if (entry.Dirty) _writeBack(entry.PageId, entry.Data);
    }

    private void Touch(Entry entry)
    {
        if (entry.Node is null) return;
        if (ReferenceEquals(_lru.Last, entry.Node)) return;
        _lru.Remove(entry.Node);
        entry.Node = _lru.AddLast(entry);
    }

    private sealed class Entry(long pageId, byte[] data, bool dirty)
    {
        public long PageId { get; } = pageId;
        public byte[] Data { get; } = data;
        public bool Dirty { get; set; } = dirty;
        public int PinCount { get; set; }
        public LinkedListNode<Entry>? Node { get; set; }
    }
}
