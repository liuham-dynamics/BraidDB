using BraidDB.Values;

namespace BraidDB.Internal;

/// <summary>
/// Persistent (immutable) ordered map backed by a deterministic treap. Updates and removals path-copy O(log N)
/// nodes, snapshots share structure, and bounded range queries prune subtrees in O(log N + matches).
/// </summary>
internal sealed class PersistentOrderedMap<TKey, TValue>
    where TKey : IComparable<TKey>
{
    private sealed class Node
    {
        public Node(TKey key, TValue value, ulong priority, Node? left, Node? right)
        {
            Key = key;
            Value = value;
            Priority = priority;
            Left = left;
            Right = right;
            Count = 1 + (left?.Count ?? 0) + (right?.Count ?? 0);
        }

        public TKey Key { get; }
        public TValue Value { get; }
        public ulong Priority { get; }
        public Node? Left { get; }
        public Node? Right { get; }
        public int Count { get; }
    }

    private readonly Node? _root;

    private PersistentOrderedMap(Node? root) => _root = root;

    public static PersistentOrderedMap<TKey, TValue> Empty { get; } = new(null);

    public int Count => _root?.Count ?? 0;

    public bool TryGetValue(TKey key, out TValue value)
    {
        var node = _root;
        while (node is not null)
        {
            var comparison = key.CompareTo(node.Key);
            if (comparison == 0)
            {
                value = node.Value;
                return true;
            }

            node = comparison < 0 ? node.Left : node.Right;
        }

        value = default!;
        return false;
    }

    public PersistentOrderedMap<TKey, TValue> SetItem(TKey key, TValue value)
        => new(Insert(_root, key, value, PriorityOf(key)));

    public PersistentOrderedMap<TKey, TValue> Remove(TKey key)
    {
        if (_root is null) return this;
        return new(Remove(_root, key));
    }

    public IEnumerable<KeyValuePair<TKey, TValue>> EnumerateAll()
        => EnumerateRange(hasLower: false, default!, lowerInclusive: false, hasUpper: false, default!, upperInclusive: false);

    public IEnumerable<KeyValuePair<TKey, TValue>> EnumerateRange(
        bool hasLower,
        TKey lower,
        bool lowerInclusive,
        bool hasUpper,
        TKey upper,
        bool upperInclusive)
    {
        if (!hasLower && !hasUpper) return EnumerateAllUnbounded(_root);
        return EnumerateRangeCore(_root, hasLower, lower, lowerInclusive, hasUpper, upper, upperInclusive);
    }

    private static IEnumerable<KeyValuePair<TKey, TValue>> EnumerateAllUnbounded(Node? node)
    {
        if (node is null) yield break;
        foreach (var pair in EnumerateAllUnbounded(node.Left)) yield return pair;
        yield return new KeyValuePair<TKey, TValue>(node.Key, node.Value);
        foreach (var pair in EnumerateAllUnbounded(node.Right)) yield return pair;
    }

    private static IEnumerable<KeyValuePair<TKey, TValue>> EnumerateRangeCore(
        Node? node,
        bool hasLower,
        TKey lower,
        bool lowerInclusive,
        bool hasUpper,
        TKey upper,
        bool upperInclusive)
    {
        if (node is null) yield break;
        var nodeCompareLower = hasLower ? node.Key.CompareTo(lower) : 1;
        var aboveLower = !hasLower || nodeCompareLower > 0 || (nodeCompareLower == 0 && lowerInclusive);
        var nodeCompareUpper = hasUpper ? node.Key.CompareTo(upper) : -1;
        var belowUpper = !hasUpper || nodeCompareUpper < 0 || (nodeCompareUpper == 0 && upperInclusive);

        // Left subtree keys are < node.Key; descend only if node.Key is above the lower bound (or unbounded).
        if (!hasLower || nodeCompareLower > 0)
        {
            foreach (var pair in EnumerateRangeCore(node.Left, hasLower, lower, lowerInclusive, hasUpper, upper, upperInclusive))
                yield return pair;
        }

        if (aboveLower && belowUpper)
            yield return new KeyValuePair<TKey, TValue>(node.Key, node.Value);

        // Right subtree keys are > node.Key; descend only if node.Key is below the upper bound (or unbounded).
        if (!hasUpper || nodeCompareUpper < 0)
        {
            foreach (var pair in EnumerateRangeCore(node.Right, hasLower, lower, lowerInclusive, hasUpper, upper, upperInclusive))
                yield return pair;
        }
    }

    private static Node Insert(Node? node, TKey key, TValue value, ulong priority)
    {
        if (node is null) return new Node(key, value, priority, null, null);
        var comparison = key.CompareTo(node.Key);
        if (comparison == 0)
            return new Node(node.Key, value, node.Priority, node.Left, node.Right);
        if (comparison < 0)
        {
            var left = Insert(node.Left, key, value, priority);
            var updated = new Node(node.Key, node.Value, node.Priority, left, node.Right);
            return left.Priority > updated.Priority ? RotateRight(updated) : updated;
        }

        var right = Insert(node.Right, key, value, priority);
        var updatedRight = new Node(node.Key, node.Value, node.Priority, node.Left, right);
        return right.Priority > updatedRight.Priority ? RotateLeft(updatedRight) : updatedRight;
    }

    private static Node? Remove(Node? node, TKey key)
    {
        if (node is null) return null;
        var comparison = key.CompareTo(node.Key);
        if (comparison < 0)
            return new Node(node.Key, node.Value, node.Priority, Remove(node.Left, key), node.Right);
        if (comparison > 0)
            return new Node(node.Key, node.Value, node.Priority, node.Left, Remove(node.Right, key));
        return Merge(node.Left, node.Right);
    }

    private static Node? Merge(Node? left, Node? right)
    {
        if (left is null) return right;
        if (right is null) return left;
        if (left.Priority > right.Priority)
            return new Node(left.Key, left.Value, left.Priority, left.Left, Merge(left.Right, right));
        return new Node(right.Key, right.Value, right.Priority, Merge(left, right.Left), right.Right);
    }

    private static Node RotateRight(Node node)
    {
        var pivot = node.Left!;
        var newRight = new Node(node.Key, node.Value, node.Priority, pivot.Right, node.Right);
        return new Node(pivot.Key, pivot.Value, pivot.Priority, pivot.Left, newRight);
    }

    private static Node RotateLeft(Node node)
    {
        var pivot = node.Right!;
        var newLeft = new Node(node.Key, node.Value, node.Priority, node.Left, pivot.Left);
        return new Node(pivot.Key, pivot.Value, pivot.Priority, newLeft, pivot.Right);
    }

    private static ulong PriorityOf(TKey key)
    {
        var value = unchecked((ulong)key.GetHashCode() + 0x9E3779B97F4A7C15UL);
        value = (value ^ (value >> 30)) * 0xBF58476D1CE4E5B9UL;
        value = (value ^ (value >> 27)) * 0x94D049BB133111EBUL;
        return value ^ (value >> 31);
    }
}

/// <summary>Identity of a model-declared property/composite index within one node or relationship type.</summary>
internal readonly record struct PropertyIndexId(int TypeId, int ConstraintId);

/// <summary>
/// Ordered composite value tuple used as a persistent property-index key. Comparison is lexicographic using the
/// shared <see cref="Values.GraphValue"/> ordering (ordinal strings, numeric cross-kind exact ordering, temporal
/// order, deterministic null/NaN placement), so index scans match predicate semantics.
/// </summary>
internal readonly struct IndexTuple : IComparable<IndexTuple>, IEquatable<IndexTuple>
{
    private readonly GraphValue[] _values;
    private readonly int _hash;

    public IndexTuple(params GraphValue[] values)
    {
        _values = values;
        var hash = new HashCode();
        hash.Add(values.Length);
        for (var i = 0; i < values.Length; i++) hash.Add(values[i]);
        _hash = hash.ToHashCode();
    }

    public int Length => _values.Length;
    public GraphValue this[int index] => _values[index];

    public int CompareTo(IndexTuple other)
    {
        var otherValues = other._values ?? [];
        var ownValues = _values ?? [];
        var length = Math.Min(ownValues.Length, otherValues.Length);
        for (var i = 0; i < length; i++)
        {
            var comparison = ownValues[i].CompareTo(otherValues[i]);
            if (comparison != 0) return comparison;
        }

        return ownValues.Length.CompareTo(otherValues.Length);
    }

    public bool Equals(IndexTuple other) => CompareTo(other) == 0;

    public override bool Equals(object? obj) => obj is IndexTuple other && Equals(other);

    public override int GetHashCode() => _hash;
}
