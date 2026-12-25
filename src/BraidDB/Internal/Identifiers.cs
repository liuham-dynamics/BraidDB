namespace BraidDB.Internal;

/// <summary>Internal physical node identifier (0 = none). Never reused during a database lifetime.</summary>
internal readonly record struct NodeId(ulong Value)
{
    public static NodeId None => new(0);

    public bool IsNone => Value == 0;
}

/// <summary>Internal physical relationship identifier (0 = none). Never reused during a database lifetime.</summary>
internal readonly record struct RelationshipId(ulong Value)
{
    public static RelationshipId None => new(0);

    public bool IsNone => Value == 0;
}

/// <summary>
/// Allocates internal IDs monotonically and never reuses them. Recovery advances high-water marks from
/// persisted state before new allocations are allowed.
/// </summary>
internal sealed class IdentifierAllocator
{
    private ulong _nextNodeId = 1;
    private ulong _nextRelationshipId = 1;

    public ulong NodeHighWaterMark => _nextNodeId - 1;
    public ulong RelationshipHighWaterMark => _nextRelationshipId - 1;

    public NodeId AllocateNodeId()
    {
        if (_nextNodeId == 0) throw new InvalidOperationException("Node identifier space exhausted.");
        return new NodeId(_nextNodeId++);
    }

    public RelationshipId AllocateRelationshipId()
    {
        if (_nextRelationshipId == 0) throw new InvalidOperationException("Relationship identifier space exhausted.");
        return new RelationshipId(_nextRelationshipId++);
    }

    public void AdvanceNodeHighWaterMark(ulong highestUsed)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(highestUsed, ulong.MaxValue);
        if (highestUsed + 1 > _nextNodeId) _nextNodeId = highestUsed + 1;
    }

    public void AdvanceRelationshipHighWaterMark(ulong highestUsed)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(highestUsed, ulong.MaxValue);
        if (highestUsed + 1 > _nextRelationshipId) _nextRelationshipId = highestUsed + 1;
    }
}

/// <summary>
/// Ordinal, case-sensitive interning table for labels, relationship types, and property keys.
/// IDs start at 1; 0 is reserved for "none".
/// </summary>
internal sealed class DictionaryTable
{
    private readonly Dictionary<string, int> _ids = new(StringComparer.Ordinal);
    private readonly List<string> _values = [string.Empty];

    public int Count => _values.Count - 1;

    public int GetOrAdd(string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);
        if (_ids.TryGetValue(value, out var existing)) return existing;
        if (_values.Count == int.MaxValue) throw new InvalidOperationException("Dictionary identifier space exhausted.");
        var id = _values.Count;
        _values.Add(value);
        _ids.Add(value, id);
        return id;
    }

    public bool TryGetId(string value, out int id) => _ids.TryGetValue(value, out id);

    public string GetString(int id)
    {
        if (id < 1 || id >= _values.Count) throw new ArgumentOutOfRangeException(nameof(id), id, "Unknown dictionary id.");
        return _values[id];
    }

    public string[] SnapshotEntries()
    {
        var result = new string[Count];
        _values.CopyTo(1, result, 0, Count);
        return result;
    }
}
