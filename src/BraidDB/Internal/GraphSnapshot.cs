using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using BraidDB.Model;
using BraidDB.Values;

namespace BraidDB.Internal;

/// <summary>
/// In-memory graph snapshot and working draft. Published snapshots are never mutated after publication; a write
/// session mutates its own copy-on-write <see cref="Clone"/> and publishes it atomically on commit. All indexes are
/// persistent immutable maps/sets, so cloning a snapshot is O(1) and a single-entity mutation does not copy or scan
/// the whole graph.
/// </summary>
internal sealed class GraphSnapshot
{
    private readonly ModelRuntime _runtime;
    private readonly IdentifierAllocator _identifiers;
    private ImmutableDictionary<NodeId, NodeRecord> _nodes;
    private ImmutableDictionary<RelationshipId, RelationshipRecord> _relationships;
    private ImmutableDictionary<int, ImmutableHashSet<NodeId>> _nodesByLabel;
    private ImmutableDictionary<int, ImmutableHashSet<RelationshipId>> _relationshipsByType;
    private ImmutableDictionary<NodeId, ImmutableHashSet<RelationshipId>> _outgoing;
    private ImmutableDictionary<NodeId, ImmutableHashSet<RelationshipId>> _incoming;
    private ImmutableDictionary<int, ImmutableDictionary<GraphValue, NodeId>> _nodeKeysByPrimaryLabel;
    private ImmutableDictionary<int, ImmutableDictionary<GraphValue, RelationshipId>> _relationshipKeysByType;
    private ImmutableDictionary<UniqueConstraintKey, NodeId> _nodeUniqueEntries;
    private ImmutableDictionary<UniqueConstraintKey, RelationshipId> _relationshipUniqueEntries;
    private ImmutableDictionary<PropertyIndexId, PersistentOrderedMap<IndexTuple, ImmutableHashSet<NodeId>>> _nodePropertyIndexes;
    private ImmutableDictionary<PropertyIndexId, PersistentOrderedMap<IndexTuple, ImmutableHashSet<RelationshipId>>> _relationshipPropertyIndexes;
    private long _version;

    private GraphSnapshot(
        ModelRuntime runtime,
        IdentifierAllocator identifiers,
        ImmutableDictionary<NodeId, NodeRecord> nodes,
        ImmutableDictionary<RelationshipId, RelationshipRecord> relationships,
        ImmutableDictionary<int, ImmutableHashSet<NodeId>> nodesByLabel,
        ImmutableDictionary<int, ImmutableHashSet<RelationshipId>> relationshipsByType,
        ImmutableDictionary<NodeId, ImmutableHashSet<RelationshipId>> outgoing,
        ImmutableDictionary<NodeId, ImmutableHashSet<RelationshipId>> incoming,
        ImmutableDictionary<int, ImmutableDictionary<GraphValue, NodeId>> nodeKeysByPrimaryLabel,
        ImmutableDictionary<int, ImmutableDictionary<GraphValue, RelationshipId>> relationshipKeysByType,
        ImmutableDictionary<UniqueConstraintKey, NodeId> nodeUniqueEntries,
        ImmutableDictionary<UniqueConstraintKey, RelationshipId> relationshipUniqueEntries,
        ImmutableDictionary<PropertyIndexId, PersistentOrderedMap<IndexTuple, ImmutableHashSet<NodeId>>> nodePropertyIndexes,
        ImmutableDictionary<PropertyIndexId, PersistentOrderedMap<IndexTuple, ImmutableHashSet<RelationshipId>>> relationshipPropertyIndexes)
    {
        _runtime = runtime;
        _identifiers = identifiers;
        _nodes = nodes;
        _relationships = relationships;
        _nodesByLabel = nodesByLabel;
        _relationshipsByType = relationshipsByType;
        _outgoing = outgoing;
        _incoming = incoming;
        _nodeKeysByPrimaryLabel = nodeKeysByPrimaryLabel;
        _relationshipKeysByType = relationshipKeysByType;
        _nodeUniqueEntries = nodeUniqueEntries;
        _relationshipUniqueEntries = relationshipUniqueEntries;
        _nodePropertyIndexes = nodePropertyIndexes;
        _relationshipPropertyIndexes = relationshipPropertyIndexes;
    }

    public static GraphSnapshot Empty(ModelRuntime runtime, IdentifierAllocator? identifiers = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        return new GraphSnapshot(
            runtime,
            identifiers ?? new IdentifierAllocator(),
            ImmutableDictionary<NodeId, NodeRecord>.Empty,
            ImmutableDictionary<RelationshipId, RelationshipRecord>.Empty,
            ImmutableDictionary<int, ImmutableHashSet<NodeId>>.Empty,
            ImmutableDictionary<int, ImmutableHashSet<RelationshipId>>.Empty,
            ImmutableDictionary<NodeId, ImmutableHashSet<RelationshipId>>.Empty,
            ImmutableDictionary<NodeId, ImmutableHashSet<RelationshipId>>.Empty,
            ImmutableDictionary<int, ImmutableDictionary<GraphValue, NodeId>>.Empty,
            ImmutableDictionary<int, ImmutableDictionary<GraphValue, RelationshipId>>.Empty,
            ImmutableDictionary<UniqueConstraintKey, NodeId>.Empty,
            ImmutableDictionary<UniqueConstraintKey, RelationshipId>.Empty,
            ImmutableDictionary<PropertyIndexId, PersistentOrderedMap<IndexTuple, ImmutableHashSet<NodeId>>>.Empty,
            ImmutableDictionary<PropertyIndexId, PersistentOrderedMap<IndexTuple, ImmutableHashSet<RelationshipId>>>.Empty);
    }

    public ModelRuntime Runtime => _runtime;
    public int NodeCount => _nodes.Count;
    public int RelationshipCount => _relationships.Count;
    public long Version => Volatile.Read(ref _version);
    public ulong NodeHighWaterMark => _identifiers.NodeHighWaterMark;
    public ulong RelationshipHighWaterMark => _identifiers.RelationshipHighWaterMark;

    public void AdvanceHighWaterMarks(ulong nodeHighWaterMark, ulong relationshipHighWaterMark)
    {
        if (nodeHighWaterMark > _identifiers.NodeHighWaterMark) _identifiers.AdvanceNodeHighWaterMark(nodeHighWaterMark);
        if (relationshipHighWaterMark > _identifiers.RelationshipHighWaterMark) _identifiers.AdvanceRelationshipHighWaterMark(relationshipHighWaterMark);
    }

    /// <summary>Creates an isolated snapshot view in O(1) by sharing the persistent immutable index roots.</summary>
    public GraphSnapshot Clone()
    {
        var clone = new GraphSnapshot(
            _runtime,
            _identifiers,
            _nodes,
            _relationships,
            _nodesByLabel,
            _relationshipsByType,
            _outgoing,
            _incoming,
            _nodeKeysByPrimaryLabel,
            _relationshipKeysByType,
            _nodeUniqueEntries,
            _relationshipUniqueEntries,
            _nodePropertyIndexes,
            _relationshipPropertyIndexes);
        clone._version = Version;
        return clone;
    }

    public void SetVersion(long version) => Volatile.Write(ref _version, version);

    public NodeId AllocateNodeId() => _identifiers.AllocateNodeId();

    public RelationshipId AllocateRelationshipId() => _identifiers.AllocateRelationshipId();

    public bool TryGetNode(NodeId id, [NotNullWhen(true)] out NodeRecord? node) => _nodes.TryGetValue(id, out node);

    public bool TryGetRelationship(RelationshipId id, [NotNullWhen(true)] out RelationshipRecord? relationship)
        => _relationships.TryGetValue(id, out relationship);

    public NodeRecord[] GetAllNodes()
        => _nodes.Values.OrderBy(node => node.Id.Value).ToArray();

    public RelationshipRecord[] GetAllRelationships()
        => _relationships.Values.OrderBy(relationship => relationship.Id.Value).ToArray();

    public NodeRecord[] GetNodesWithLabel(int labelId)
    {
        if (!_nodesByLabel.TryGetValue(labelId, out var ids) || ids.IsEmpty) return [];
        return ids.Select(id => _nodes[id]).OrderBy(node => node.Id.Value).ToArray();
    }

    public RelationshipRecord[] GetRelationshipsOfType(int typeId)
    {
        if (!_relationshipsByType.TryGetValue(typeId, out var ids) || ids.IsEmpty) return [];
        return ids.Select(id => _relationships[id]).OrderBy(relationship => relationship.Id.Value).ToArray();
    }

    public RelationshipId[] GetOutgoing(NodeId nodeId, int? typeId = null) => GetAdjacent(_outgoing, nodeId, typeId);

    public RelationshipId[] GetIncoming(NodeId nodeId, int? typeId = null) => GetAdjacent(_incoming, nodeId, typeId);

    public RelationshipId[] GetIncident(NodeId nodeId, int? typeId = null)
    {
        var result = new HashSet<RelationshipId>();
        foreach (var id in GetAdjacent(_outgoing, nodeId, typeId)) result.Add(id);
        foreach (var id in GetAdjacent(_incoming, nodeId, typeId)) result.Add(id);
        return result.OrderBy(id => id.Value).ToArray();
    }

    public bool TryGetNodeIdByKey(int primaryLabelId, GraphValue key, out NodeId nodeId)
    {
        if (_nodeKeysByPrimaryLabel.TryGetValue(primaryLabelId, out var keys))
            return keys.TryGetValue(key, out nodeId);
        nodeId = NodeId.None;
        return false;
    }

    public bool TryGetRelationshipIdByKey(int typeId, GraphValue key, out RelationshipId relationshipId)
    {
        if (_relationshipKeysByType.TryGetValue(typeId, out var keys))
            return keys.TryGetValue(key, out relationshipId);
        relationshipId = RelationshipId.None;
        return false;
    }

    /// <summary>O(log N) lookup backing unique non-key property validation.</summary>
    public bool HasNodeWithUniqueProperty(int primaryLabelId, int propertyId, GraphValue value, NodeId? exclude)
        => _nodeUniqueEntries.TryGetValue(new UniqueConstraintKey(primaryLabelId, propertyId, new GraphKey([value])), out var existing)
            && (exclude is not { } excluded || existing != excluded);

    /// <summary>O(log N) lookup backing composite unique index validation.</summary>
    public bool HasNodeWithUniqueIndex(int primaryLabelId, int indexOrdinal, IReadOnlyList<GraphValue> values, NodeId? exclude)
        => _nodeUniqueEntries.TryGetValue(new UniqueConstraintKey(primaryLabelId, CompositeConstraintId(indexOrdinal), new GraphKey(values)), out var existing)
            && (exclude is not { } excluded || existing != excluded);

    /// <summary>O(log N) lookup backing unique non-key relationship property validation.</summary>
    public bool HasRelationshipWithUniqueProperty(int typeId, int propertyId, GraphValue value, RelationshipId? exclude)
        => _relationshipUniqueEntries.TryGetValue(new UniqueConstraintKey(typeId, propertyId, new GraphKey([value])), out var existing)
            && (exclude is not { } excluded || existing != excluded);

    /// <summary>O(log N) lookup backing composite unique relationship index validation.</summary>
    public bool HasRelationshipWithUniqueIndex(int typeId, int indexOrdinal, IReadOnlyList<GraphValue> values, RelationshipId? exclude)
        => _relationshipUniqueEntries.TryGetValue(new UniqueConstraintKey(typeId, CompositeConstraintId(indexOrdinal), new GraphKey(values)), out var existing)
            && (exclude is not { } excluded || existing != excluded);

    /// <summary>O(log N + matches) ordered property/composite index scan for nodes of a type.</summary>
    public NodeId[] GetNodeIdsByIndex(
        int primaryLabelId,
        int constraintId,
        bool hasLower,
        IndexTuple lower,
        bool lowerInclusive,
        bool hasUpper,
        IndexTuple upper,
        bool upperInclusive)
    {
        if (!_nodePropertyIndexes.TryGetValue(new PropertyIndexId(primaryLabelId, constraintId), out var map) || map.Count == 0)
            return [];
        var ids = new HashSet<NodeId>();
        foreach (var pair in map.EnumerateRange(hasLower, lower, lowerInclusive, hasUpper, upper, upperInclusive))
        {
            foreach (var id in pair.Value)
            {
                if (_nodes.ContainsKey(id)) ids.Add(id);
            }
        }

        return ids.OrderBy(id => id.Value).ToArray();
    }

    /// <summary>O(log N + matches) ordered property/composite index scan for relationships of a type.</summary>
    public RelationshipId[] GetRelationshipIdsByIndex(
        int typeId,
        int constraintId,
        bool hasLower,
        IndexTuple lower,
        bool lowerInclusive,
        bool hasUpper,
        IndexTuple upper,
        bool upperInclusive)
    {
        if (!_relationshipPropertyIndexes.TryGetValue(new PropertyIndexId(typeId, constraintId), out var map) || map.Count == 0)
            return [];
        var ids = new HashSet<RelationshipId>();
        foreach (var pair in map.EnumerateRange(hasLower, lower, lowerInclusive, hasUpper, upper, upperInclusive))
        {
            foreach (var id in pair.Value)
            {
                if (_relationships.ContainsKey(id)) ids.Add(id);
            }
        }

        return ids.OrderBy(id => id.Value).ToArray();
    }

    /// <summary>Diagnostic count of entries (entity memberships) in one node property/composite index.</summary>
    public int CountNodeIndexEntries(int primaryLabelId, int constraintId)
    {
        if (!_nodePropertyIndexes.TryGetValue(new PropertyIndexId(primaryLabelId, constraintId), out var map)) return 0;
        var count = 0;
        foreach (var pair in map.EnumerateAll()) count += pair.Value.Count;
        return count;
    }

    /// <summary>Diagnostic count of entries (entity memberships) in one relationship property/composite index.</summary>
    public int CountRelationshipIndexEntries(int typeId, int constraintId)
    {
        if (!_relationshipPropertyIndexes.TryGetValue(new PropertyIndexId(typeId, constraintId), out var map)) return 0;
        var count = 0;
        foreach (var pair in map.EnumerateAll()) count += pair.Value.Count;
        return count;
    }

    public int CountNodesWithLabel(int labelId)
        => _nodesByLabel.TryGetValue(labelId, out var ids) ? ids.Count : 0;

    public int CountRelationshipsOfType(int typeId)
        => _relationshipsByType.TryGetValue(typeId, out var ids) ? ids.Count : 0;

    /// <summary>
    /// Verifies every maintained in-memory index (label/type postings, adjacency, external keys, unique constraints,
    /// and property/composite ordered indexes) against the entity records. Used by CheckAsync/RepairAsync drift checks.
    /// </summary>
    public List<string> ValidateIndexes()
    {
        var issues = new List<string>();
        var expectedLabels = new Dictionary<int, HashSet<NodeId>>();
        var expectedRelTypes = new Dictionary<int, HashSet<RelationshipId>>();
        var expectedOut = new Dictionary<NodeId, HashSet<RelationshipId>>();
        var expectedIn = new Dictionary<NodeId, HashSet<RelationshipId>>();
        var expectedNodeKeys = new Dictionary<int, Dictionary<GraphValue, NodeId>>();
        var expectedRelKeys = new Dictionary<int, Dictionary<GraphValue, RelationshipId>>();
        var expectedNodeUnique = new Dictionary<UniqueConstraintKey, NodeId>();
        var expectedRelUnique = new Dictionary<UniqueConstraintKey, RelationshipId>();
        var expectedNodePropertyIndexes = new Dictionary<PropertyIndexId, Dictionary<IndexTuple, HashSet<NodeId>>>();
        var expectedRelPropertyIndexes = new Dictionary<PropertyIndexId, Dictionary<IndexTuple, HashSet<RelationshipId>>>();

        foreach (var node in _nodes.Values)
        {
            foreach (var labelId in node.LabelIds) AddExpectedSet(expectedLabels, labelId, node.Id);
            if (node.PrimaryLabelId != 0)
            {
                var keyPropertyId = _runtime.GetKeyPropertyIdForPrimaryLabel(node.PrimaryLabelId);
                if (keyPropertyId is not null && node.TryGetProperty(keyPropertyId.Value, out var key))
                    AddExpectedMap(expectedNodeKeys, node.PrimaryLabelId, key, node.Id);
                var type = _runtime.FindNodeTypeByPrimaryLabel(node.PrimaryLabelId);
                if (type is not null)
                {
                    foreach (var property in type.Properties.Properties)
                    {
                        if (!property.Unique || property.IsKey) continue;
                        if (!node.TryGetProperty(property.Id, out var value)) continue;
                        expectedNodeUnique[new UniqueConstraintKey(node.PrimaryLabelId, property.Id, new GraphKey([value]))] = node.Id;
                    }

                    var indexes = type.Definition.Indexes;
                    for (var indexOrdinal = 0; indexOrdinal < indexes.Count; indexOrdinal++)
                    {
                        var index = indexes[indexOrdinal];
                        if (index.Unique && TryBuildIndexTuple(type.Properties, index, node.Properties, out var values))
                            expectedNodeUnique[new UniqueConstraintKey(node.PrimaryLabelId, CompositeConstraintId(indexOrdinal), new GraphKey(values))] = node.Id;
                    }

                    foreach (var property in type.Properties.Properties)
                    {
                        if (!property.Indexed || !node.TryGetProperty(property.Id, out var value)) continue;
                        AddExpectedIndex(expectedNodePropertyIndexes, new PropertyIndexId(node.PrimaryLabelId, property.Id), new IndexTuple(value), node.Id);
                    }

                    for (var indexOrdinal = 0; indexOrdinal < indexes.Count; indexOrdinal++)
                    {
                        if (!TryBuildCompositePropertyIndexTuple(type.Properties, indexes[indexOrdinal], node.Properties, out var tuple)) continue;
                        AddExpectedIndex(expectedNodePropertyIndexes, new PropertyIndexId(node.PrimaryLabelId, CompositeConstraintId(indexOrdinal)), tuple, node.Id);
                    }
                }
            }
        }

        foreach (var relationship in _relationships.Values)
        {
            AddExpectedSet(expectedRelTypes, relationship.TypeId, relationship.Id);
            AddExpectedSet(expectedOut, relationship.Source, relationship.Id);
            AddExpectedSet(expectedIn, relationship.Target, relationship.Id);
            var keyPropertyId = _runtime.GetKeyPropertyIdForRelationshipType(relationship.TypeId);
            if (keyPropertyId is not null && relationship.TryGetProperty(keyPropertyId.Value, out var key))
                AddExpectedMap(expectedRelKeys, relationship.TypeId, key, relationship.Id);
            var type = _runtime.FindRelationshipTypeByTypeId(relationship.TypeId);
            if (type is null) continue;
            foreach (var property in type.Properties.Properties)
            {
                if (!property.Unique || property.IsKey) continue;
                if (!relationship.TryGetProperty(property.Id, out var value)) continue;
                expectedRelUnique[new UniqueConstraintKey(relationship.TypeId, property.Id, new GraphKey([value]))] = relationship.Id;
            }

            var indexes = type.Definition.Indexes;
            for (var indexOrdinal = 0; indexOrdinal < indexes.Count; indexOrdinal++)
            {
                var index = indexes[indexOrdinal];
                if (index.Unique && TryBuildIndexTuple(type.Properties, index, relationship.Properties, out var values))
                    expectedRelUnique[new UniqueConstraintKey(relationship.TypeId, CompositeConstraintId(indexOrdinal), new GraphKey(values))] = relationship.Id;
            }

            foreach (var property in type.Properties.Properties)
            {
                if (!property.Indexed || !relationship.TryGetProperty(property.Id, out var value)) continue;
                AddExpectedIndex(expectedRelPropertyIndexes, new PropertyIndexId(relationship.TypeId, property.Id), new IndexTuple(value), relationship.Id);
            }

            for (var indexOrdinal = 0; indexOrdinal < indexes.Count; indexOrdinal++)
            {
                if (!TryBuildCompositePropertyIndexTuple(type.Properties, indexes[indexOrdinal], relationship.Properties, out var tuple)) continue;
                AddExpectedIndex(expectedRelPropertyIndexes, new PropertyIndexId(relationship.TypeId, CompositeConstraintId(indexOrdinal)), tuple, relationship.Id);
            }
        }

        ComparePosting(_nodesByLabel, expectedLabels, "label index", issues);
        ComparePosting(_relationshipsByType, expectedRelTypes, "relationship-type index", issues);
        ComparePosting(_outgoing, expectedOut, "outgoing adjacency index", issues);
        ComparePosting(_incoming, expectedIn, "incoming adjacency index", issues);
        CompareKeyMap(_nodeKeysByPrimaryLabel, expectedNodeKeys, "node external-key index", issues);
        CompareKeyMap(_relationshipKeysByType, expectedRelKeys, "relationship external-key index", issues);
        CompareUnique(_nodeUniqueEntries, expectedNodeUnique, "node unique index", issues);
        CompareUnique(_relationshipUniqueEntries, expectedRelUnique, "relationship unique index", issues);
        ComparePropertyIndexes(_nodePropertyIndexes, expectedNodePropertyIndexes, DescribeNodePropertyIndex, "node property index", issues);
        ComparePropertyIndexes(_relationshipPropertyIndexes, expectedRelPropertyIndexes, id => $"constraint:{id.ConstraintId}", "relationship property index", issues);
        return issues;
    }

    internal void RemoveNodeFromLabelIndexForTests(int labelId, NodeId nodeId)
        => RemoveLabelNode(ref _nodesByLabel, labelId, nodeId);

    internal void RemoveNodeFromPropertyIndexForTests(int primaryLabelId, int constraintId, NodeId nodeId)
    {
        var indexId = new PropertyIndexId(primaryLabelId, constraintId);
        if (!_nodePropertyIndexes.TryGetValue(indexId, out var map)) return;
        var updated = map;
        foreach (var pair in map.EnumerateAll().ToArray())
        {
            var bucket = pair.Value.Remove(nodeId);
            if (bucket.Count == pair.Value.Count) continue;
            updated = bucket.IsEmpty ? updated.Remove(pair.Key) : updated.SetItem(pair.Key, bucket);
        }

        _nodePropertyIndexes = updated.Count == 0
            ? _nodePropertyIndexes.Remove(indexId)
            : _nodePropertyIndexes.SetItem(indexId, updated);
    }

    private string DescribeNodePropertyIndex(PropertyIndexId id)
    {
        var type = _runtime.FindNodeTypeByPrimaryLabel(id.TypeId);
        if (type is null) return $"constraint:{id.ConstraintId}";
        if (id.ConstraintId > 0 && type.Properties.ById.TryGetValue(id.ConstraintId, out var property))
            return "ix_" + type.Label + "_" + property.Name;
        if (id.ConstraintId < 0)
        {
            var ordinal = -id.ConstraintId - 1;
            if (ordinal >= 0 && ordinal < type.Definition.Indexes.Count) return type.Definition.Indexes[ordinal].Name;
        }

        return $"constraint:{id.ConstraintId}";
    }

    private static void AddExpectedSet<TKey, TId>(Dictionary<TKey, HashSet<TId>> map, TKey key, TId id)
        where TKey : notnull
    {
        if (!map.TryGetValue(key, out var set))
        {
            set = [];
            map.Add(key, set);
        }

        set.Add(id);
    }

    private static void AddExpectedMap<TKey, TValue>(Dictionary<int, Dictionary<TKey, TValue>> map, int ownerId, TKey key, TValue value)
        where TKey : notnull
    {
        if (!map.TryGetValue(ownerId, out var inner))
        {
            inner = [];
            map.Add(ownerId, inner);
        }

        inner[key] = value;
    }

    private static void AddExpectedIndex<TKey, TId>(Dictionary<PropertyIndexId, Dictionary<TKey, HashSet<TId>>> map, PropertyIndexId indexId, TKey key, TId id)
        where TKey : notnull
    {
        if (!map.TryGetValue(indexId, out var inner))
        {
            inner = [];
            map.Add(indexId, inner);
        }

        if (!inner.TryGetValue(key, out var bucket))
        {
            bucket = [];
            inner.Add(key, bucket);
        }

        bucket.Add(id);
    }

    private static void ComparePosting<TKey, TId>(
        ImmutableDictionary<TKey, ImmutableHashSet<TId>> actual,
        Dictionary<TKey, HashSet<TId>> expected,
        string name,
        List<string> issues)
        where TKey : notnull
        where TId : notnull
    {
        foreach (var (key, expectedIds) in expected)
        {
            if (!actual.TryGetValue(key, out var actualIds))
            {
                issues.Add($"Index drift: {name} posting {key} is missing ({expectedIds.Count} entities expected).");
                continue;
            }

            foreach (var id in expectedIds)
            {
                if (!actualIds.Contains(id)) issues.Add($"Index drift: {name} posting {key} is missing entity {id}.");
            }

            foreach (var id in actualIds)
            {
                if (!expectedIds.Contains(id)) issues.Add($"Index drift: {name} posting {key} contains stale entity {id}.");
            }
        }

        foreach (var (key, actualIds) in actual)
        {
            if (!expected.ContainsKey(key)) issues.Add($"Index drift: {name} contains stale posting {key} ({actualIds.Count} entities).");
        }
    }

    private static void CompareKeyMap<TValue>(
        ImmutableDictionary<int, ImmutableDictionary<GraphValue, TValue>> actual,
        Dictionary<int, Dictionary<GraphValue, TValue>> expected,
        string name,
        List<string> issues)
    {
        foreach (var (ownerId, expectedKeys) in expected)
        {
            if (!actual.TryGetValue(ownerId, out var actualKeys))
            {
                issues.Add($"Index drift: {name} for type {ownerId} is missing.");
                continue;
            }

            foreach (var (key, value) in expectedKeys)
            {
                if (!actualKeys.TryGetValue(key, out var actualValue) || !EqualityComparer<TValue>.Default.Equals(actualValue, value))
                    issues.Add($"Index drift: {name} for type {ownerId} is missing/stale an entity entry.");
            }

            if (actualKeys.Count != expectedKeys.Count)
                issues.Add($"Index drift: {name} for type {ownerId} has {actualKeys.Count} entries, expected {expectedKeys.Count}.");
        }

        foreach (var ownerId in actual.Keys)
        {
            if (!expected.ContainsKey(ownerId)) issues.Add($"Index drift: {name} contains stale type {ownerId} entries.");
        }
    }

    private static void CompareUnique<TValue>(
        ImmutableDictionary<UniqueConstraintKey, TValue> actual,
        Dictionary<UniqueConstraintKey, TValue> expected,
        string name,
        List<string> issues)
    {
        foreach (var (key, value) in expected)
        {
            if (!actual.TryGetValue(key, out var actualValue) || !EqualityComparer<TValue>.Default.Equals(actualValue, value))
                issues.Add($"Index drift: {name} constraint {key.ConstraintId} on type {key.TypeId} is missing/stale an entity entry.");
        }

        foreach (var (key, _) in actual)
        {
            if (!expected.ContainsKey(key))
                issues.Add($"Index drift: {name} constraint {key.ConstraintId} on type {key.TypeId} contains a stale entry.");
        }
    }

    private static void ComparePropertyIndexes<TId>(
        ImmutableDictionary<PropertyIndexId, PersistentOrderedMap<IndexTuple, ImmutableHashSet<TId>>> actual,
        Dictionary<PropertyIndexId, Dictionary<IndexTuple, HashSet<TId>>> expected,
        Func<PropertyIndexId, string> nameOf,
        string name,
        List<string> issues)
        where TId : notnull
    {
        foreach (var (indexId, expectedTuples) in expected)
        {
            if (!actual.TryGetValue(indexId, out var actualMap))
            {
                issues.Add($"Index drift: {name} '{nameOf(indexId)}' is missing.");
                continue;
            }

            foreach (var (tuple, expectedIds) in expectedTuples)
            {
                if (!actualMap.TryGetValue(tuple, out var actualIds))
                {
                    issues.Add($"Index drift: {name} '{nameOf(indexId)}' is missing {expectedIds.Count} entity member(s).");
                    continue;
                }

                foreach (var id in expectedIds)
                {
                    if (!actualIds.Contains(id)) issues.Add($"Index drift: {name} '{nameOf(indexId)}' is missing entity {id}.");
                }

                foreach (var id in actualIds)
                {
                    if (!expectedIds.Contains(id)) issues.Add($"Index drift: {name} '{nameOf(indexId)}' contains stale entity {id}.");
                }
            }

            foreach (var pair in actualMap.EnumerateAll())
            {
                if (!expectedTuples.ContainsKey(pair.Key))
                    issues.Add($"Index drift: {name} '{nameOf(indexId)}' contains stale key bucket ({pair.Value.Count} entities).");
            }
        }

        foreach (var indexId in actual.Keys)
        {
            if (!expected.ContainsKey(indexId)) issues.Add($"Index drift: {name} '{nameOf(indexId)}' is stale/unreferenced.");
        }
    }

    public void AddNode(NodeRecord node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (_nodes.ContainsKey(node.Id)) throw new InvalidOperationException($"Node {node.Id.Value} already exists.");
        _nodes = _nodes.Add(node.Id, node);
        try
        {
            AddNodeIndexes(node);
        }
        catch
        {
            _nodes = _nodes.Remove(node.Id);
            RemoveNodeIndexes(node);
            throw;
        }
    }

    public void ReplaceNode(NodeRecord node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (!_nodes.TryGetValue(node.Id, out var existing))
            throw new InvalidOperationException($"Node {node.Id.Value} does not exist.");
        RemoveNodeIndexes(existing);
        _nodes = _nodes.SetItem(node.Id, node);
        try
        {
            AddNodeIndexes(node);
        }
        catch
        {
            _nodes = _nodes.SetItem(node.Id, existing);
            RemoveNodeIndexes(node);
            AddNodeIndexes(existing);
            throw;
        }
    }

    public bool RemoveNode(NodeId id)
    {
        if (!_nodes.TryGetValue(id, out var existing)) return false;
        if ((_outgoing.TryGetValue(id, out var outList) && !outList.IsEmpty)
            || (_incoming.TryGetValue(id, out var inList) && !inList.IsEmpty))
        {
            throw new InvalidOperationException($"Node {id.Value} still has incident relationships.");
        }

        RemoveNodeIndexes(existing);
        _outgoing = _outgoing.Remove(id);
        _incoming = _incoming.Remove(id);
        _nodes = _nodes.Remove(id);
        return true;
    }

    public void AddRelationship(RelationshipRecord relationship)
    {
        ArgumentNullException.ThrowIfNull(relationship);
        if (!_nodes.ContainsKey(relationship.Source) || !_nodes.ContainsKey(relationship.Target))
            throw new InvalidOperationException($"Relationship {relationship.Id.Value} references a missing endpoint.");
        if (_relationships.ContainsKey(relationship.Id))
            throw new InvalidOperationException($"Relationship {relationship.Id.Value} already exists.");
        _relationships = _relationships.Add(relationship.Id, relationship);
        try
        {
            AddRelationshipIndexes(relationship);
            AddAdjacency(ref _outgoing, relationship.Source, relationship.Id);
            AddAdjacency(ref _incoming, relationship.Target, relationship.Id);
        }
        catch
        {
            RemoveRelationshipIndexes(relationship);
            RemoveAdjacency(ref _outgoing, relationship.Source, relationship.Id);
            RemoveAdjacency(ref _incoming, relationship.Target, relationship.Id);
            _relationships = _relationships.Remove(relationship.Id);
            throw;
        }
    }

    public void ReplaceRelationship(RelationshipRecord relationship)
    {
        ArgumentNullException.ThrowIfNull(relationship);
        if (!_relationships.TryGetValue(relationship.Id, out var existing))
            throw new InvalidOperationException($"Relationship {relationship.Id.Value} does not exist.");
        if (!_nodes.ContainsKey(relationship.Source) || !_nodes.ContainsKey(relationship.Target))
            throw new InvalidOperationException($"Relationship {relationship.Id.Value} references a missing endpoint.");
        RemoveRelationshipIndexes(existing);
        RemoveAdjacency(ref _outgoing, existing.Source, existing.Id);
        RemoveAdjacency(ref _incoming, existing.Target, existing.Id);
        _relationships = _relationships.SetItem(relationship.Id, relationship);
        try
        {
            AddRelationshipIndexes(relationship);
            AddAdjacency(ref _outgoing, relationship.Source, relationship.Id);
            AddAdjacency(ref _incoming, relationship.Target, relationship.Id);
        }
        catch
        {
            _relationships = _relationships.SetItem(relationship.Id, existing);
            RemoveRelationshipIndexes(relationship);
            RemoveAdjacency(ref _outgoing, relationship.Source, relationship.Id);
            RemoveAdjacency(ref _incoming, relationship.Target, relationship.Id);
            AddRelationshipIndexes(existing);
            AddAdjacency(ref _outgoing, existing.Source, existing.Id);
            AddAdjacency(ref _incoming, existing.Target, existing.Id);
            throw;
        }
    }

    public bool RemoveRelationship(RelationshipId id)
    {
        if (!_relationships.TryGetValue(id, out var existing)) return false;
        RemoveRelationshipIndexes(existing);
        RemoveAdjacency(ref _outgoing, existing.Source, id);
        RemoveAdjacency(ref _incoming, existing.Target, id);
        _relationships = _relationships.Remove(id);
        return true;
    }

    private RelationshipId[] GetAdjacent(
        ImmutableDictionary<NodeId, ImmutableHashSet<RelationshipId>> map,
        NodeId nodeId,
        int? typeId)
    {
        if (!map.TryGetValue(nodeId, out var ids) || ids.IsEmpty) return [];
        return ids
            .Where(id => typeId is null || _relationships[id].TypeId == typeId.Value)
            .OrderBy(id => id.Value)
            .ToArray();
    }

    private void AddNodeIndexes(NodeRecord node)
    {
        var nodeType = _runtime.FindNodeTypeByPrimaryLabel(node.PrimaryLabelId);
        if (nodeType is not null) ValidateNodePropertyTypes(node, nodeType);
        foreach (var labelId in node.LabelIds)
            AddLabelNode(ref _nodesByLabel, labelId, node.Id);

        if (node.PrimaryLabelId != 0)
        {
            var keyPropertyId = _runtime.GetKeyPropertyIdForPrimaryLabel(node.PrimaryLabelId);
            if (keyPropertyId is not null && node.TryGetProperty(keyPropertyId.Value, out var key))
            {
                if (!_nodeKeysByPrimaryLabel.TryGetValue(node.PrimaryLabelId, out var keys))
                    keys = ImmutableDictionary<GraphValue, NodeId>.Empty;
                if (keys.TryGetValue(key, out var existing) && existing != node.Id)
                    throw new UniqueConstraintViolationException($"Node type '{_runtime.GetLabelName(node.PrimaryLabelId)}' already contains a node with the same external key.");
                _nodeKeysByPrimaryLabel = _nodeKeysByPrimaryLabel.SetItem(node.PrimaryLabelId, keys.SetItem(key, node.Id));
            }

            var type = _runtime.FindNodeTypeByPrimaryLabel(node.PrimaryLabelId);
            if (type is not null)
            {
                foreach (var property in type.Properties.Properties)
                {
                    if (!property.Unique || property.IsKey) continue;
                    if (!node.TryGetProperty(property.Id, out var value)) continue;
                    AddNodeUniqueEntry(
                        new UniqueConstraintKey(node.PrimaryLabelId, property.Id, new GraphKey([value])),
                        node.Id,
                        $"Node type '{type.Label}' unique property '{property.Name}' is already assigned to another node.");
                }

                var indexes = type.Definition.Indexes;
                for (var indexOrdinal = 0; indexOrdinal < indexes.Count; indexOrdinal++)
                {
                    var index = indexes[indexOrdinal];
                    if (!index.Unique) continue;
                    if (!TryBuildIndexTuple(type.Properties, index, node.Properties, out var values)) continue;
                    AddNodeUniqueEntry(
                        new UniqueConstraintKey(node.PrimaryLabelId, CompositeConstraintId(indexOrdinal), new GraphKey(values)),
                        node.Id,
                        $"Node type '{type.Label}' composite unique constraint '{index.Name}' is already satisfied by another node.");
                }

                AddNodePropertyIndexes(node, type);
            }
        }
    }

    private void RemoveNodeIndexes(NodeRecord node)
    {
        foreach (var labelId in node.LabelIds)
            RemoveLabelNode(ref _nodesByLabel, labelId, node.Id);

        if (node.PrimaryLabelId != 0)
        {
            var keyPropertyId = _runtime.GetKeyPropertyIdForPrimaryLabel(node.PrimaryLabelId);
            if (keyPropertyId is not null && node.TryGetProperty(keyPropertyId.Value, out var key)
                && _nodeKeysByPrimaryLabel.TryGetValue(node.PrimaryLabelId, out var keys)
                && keys.TryGetValue(key, out var existing) && existing == node.Id)
            {
                keys = keys.Remove(key);
                _nodeKeysByPrimaryLabel = keys.Count == 0
                    ? _nodeKeysByPrimaryLabel.Remove(node.PrimaryLabelId)
                    : _nodeKeysByPrimaryLabel.SetItem(node.PrimaryLabelId, keys);
            }

            var type = _runtime.FindNodeTypeByPrimaryLabel(node.PrimaryLabelId);
            if (type is not null)
            {
                foreach (var property in type.Properties.Properties)
                {
                    if (!property.Unique || property.IsKey) continue;
                    if (!node.TryGetProperty(property.Id, out var value)) continue;
                    RemoveNodeUniqueEntry(new UniqueConstraintKey(node.PrimaryLabelId, property.Id, new GraphKey([value])), node.Id);
                }

                var indexes = type.Definition.Indexes;
                for (var indexOrdinal = 0; indexOrdinal < indexes.Count; indexOrdinal++)
                {
                    var index = indexes[indexOrdinal];
                    if (!index.Unique) continue;
                    if (!TryBuildIndexTuple(type.Properties, index, node.Properties, out var values)) continue;
                    RemoveNodeUniqueEntry(new UniqueConstraintKey(node.PrimaryLabelId, CompositeConstraintId(indexOrdinal), new GraphKey(values)), node.Id);
                }

                RemoveNodePropertyIndexes(node, type);
            }
        }
    }

    private void AddNodeUniqueEntry(UniqueConstraintKey key, NodeId nodeId, string duplicateMessage)
    {
        if (_nodeUniqueEntries.TryGetValue(key, out var existing) && existing != nodeId)
            throw new UniqueConstraintViolationException(duplicateMessage);
        _nodeUniqueEntries = _nodeUniqueEntries.SetItem(key, nodeId);
    }

    private void RemoveNodeUniqueEntry(UniqueConstraintKey key, NodeId nodeId)
    {
        if (_nodeUniqueEntries.TryGetValue(key, out var existing) && existing == nodeId)
            _nodeUniqueEntries = _nodeUniqueEntries.Remove(key);
    }

    private void AddRelationshipIndexes(RelationshipRecord relationship)
    {
        var relationshipType = _runtime.FindRelationshipTypeByTypeId(relationship.TypeId);
        if (relationshipType is not null) ValidateRelationshipPropertyTypes(relationship, relationshipType);
        AddRelationshipToType(ref _relationshipsByType, relationship.TypeId, relationship.Id);
        var keyPropertyId = _runtime.GetKeyPropertyIdForRelationshipType(relationship.TypeId);
        if (keyPropertyId is not null && relationship.TryGetProperty(keyPropertyId.Value, out var key))
        {
            if (!_relationshipKeysByType.TryGetValue(relationship.TypeId, out var keys))
                keys = ImmutableDictionary<GraphValue, RelationshipId>.Empty;
            if (keys.TryGetValue(key, out var existing) && existing != relationship.Id)
                throw new UniqueConstraintViolationException($"Relationship type '{_runtime.GetRelationshipTypeName(relationship.TypeId)}' already contains a relationship with the same external key.");
            _relationshipKeysByType = _relationshipKeysByType.SetItem(relationship.TypeId, keys.SetItem(key, relationship.Id));
        }

        var type = _runtime.FindRelationshipTypeByTypeId(relationship.TypeId);
        if (type is null) return;
        foreach (var property in type.Properties.Properties)
        {
            if (!property.Unique || property.IsKey) continue;
            if (!relationship.TryGetProperty(property.Id, out var value)) continue;
            AddRelationshipUniqueEntry(
                new UniqueConstraintKey(relationship.TypeId, property.Id, new GraphKey([value])),
                relationship.Id,
                $"Relationship type '{type.Type}' unique property '{property.Name}' is already assigned to another relationship.");
        }

        var indexes = type.Definition.Indexes;
        for (var indexOrdinal = 0; indexOrdinal < indexes.Count; indexOrdinal++)
        {
            var index = indexes[indexOrdinal];
            if (!index.Unique) continue;
            if (!TryBuildIndexTuple(type.Properties, index, relationship.Properties, out var values)) continue;
            AddRelationshipUniqueEntry(
                new UniqueConstraintKey(relationship.TypeId, CompositeConstraintId(indexOrdinal), new GraphKey(values)),
                relationship.Id,
                $"Relationship type '{type.Type}' composite unique constraint '{index.Name}' is already satisfied by another relationship.");
        }

        AddRelationshipPropertyIndexes(relationship, type);
    }

    private void RemoveRelationshipIndexes(RelationshipRecord relationship)
    {
        RemoveRelationshipFromType(ref _relationshipsByType, relationship.TypeId, relationship.Id);
        var keyPropertyId = _runtime.GetKeyPropertyIdForRelationshipType(relationship.TypeId);
        if (keyPropertyId is not null && relationship.TryGetProperty(keyPropertyId.Value, out var key)
            && _relationshipKeysByType.TryGetValue(relationship.TypeId, out var keys)
            && keys.TryGetValue(key, out var existing) && existing == relationship.Id)
        {
            keys = keys.Remove(key);
            _relationshipKeysByType = keys.Count == 0
                ? _relationshipKeysByType.Remove(relationship.TypeId)
                : _relationshipKeysByType.SetItem(relationship.TypeId, keys);
        }

        var type = _runtime.FindRelationshipTypeByTypeId(relationship.TypeId);
        if (type is null) return;
        foreach (var property in type.Properties.Properties)
        {
            if (!property.Unique || property.IsKey) continue;
            if (!relationship.TryGetProperty(property.Id, out var value)) continue;
            RemoveRelationshipUniqueEntry(new UniqueConstraintKey(relationship.TypeId, property.Id, new GraphKey([value])), relationship.Id);
        }

        var indexes = type.Definition.Indexes;
        for (var indexOrdinal = 0; indexOrdinal < indexes.Count; indexOrdinal++)
        {
            var index = indexes[indexOrdinal];
            if (!index.Unique) continue;
            if (!TryBuildIndexTuple(type.Properties, index, relationship.Properties, out var values)) continue;
            RemoveRelationshipUniqueEntry(new UniqueConstraintKey(relationship.TypeId, CompositeConstraintId(indexOrdinal), new GraphKey(values)), relationship.Id);
        }

        RemoveRelationshipPropertyIndexes(relationship, type);
    }

    private void AddRelationshipUniqueEntry(UniqueConstraintKey key, RelationshipId relationshipId, string duplicateMessage)
    {
        if (_relationshipUniqueEntries.TryGetValue(key, out var existing) && existing != relationshipId)
            throw new UniqueConstraintViolationException(duplicateMessage);
        _relationshipUniqueEntries = _relationshipUniqueEntries.SetItem(key, relationshipId);
    }

    private void RemoveRelationshipUniqueEntry(UniqueConstraintKey key, RelationshipId relationshipId)
    {
        if (_relationshipUniqueEntries.TryGetValue(key, out var existing) && existing == relationshipId)
            _relationshipUniqueEntries = _relationshipUniqueEntries.Remove(key);
    }

    private static void ValidateNodePropertyTypes(NodeRecord node, NodeTypeRuntime type)
    {
        foreach (var (propertyId, value) in node.Properties)
        {
            if (type.Properties.ById.TryGetValue(propertyId, out var property))
                GraphValueValidator.Validate(property, value);
        }
    }

    private static void ValidateRelationshipPropertyTypes(RelationshipRecord relationship, RelationshipTypeRuntime type)
    {
        foreach (var (propertyId, value) in relationship.Properties)
        {
            if (type.Properties.ById.TryGetValue(propertyId, out var property))
                GraphValueValidator.Validate(property, value);
        }
    }

    private void AddNodePropertyIndexes(NodeRecord node, NodeTypeRuntime type)
    {
        foreach (var property in type.Properties.Properties)
        {
            if (!property.Indexed) continue;
            if (!node.TryGetProperty(property.Id, out var value)) continue;
            AddNodeIndexEntry(new PropertyIndexId(node.PrimaryLabelId, property.Id), new IndexTuple(value), node.Id);
        }

        var indexes = type.Definition.Indexes;
        for (var indexOrdinal = 0; indexOrdinal < indexes.Count; indexOrdinal++)
        {
            var index = indexes[indexOrdinal];
            if (!TryBuildCompositePropertyIndexTuple(type.Properties, index, node.Properties, out var tuple)) continue;
            AddNodeIndexEntry(new PropertyIndexId(node.PrimaryLabelId, CompositeConstraintId(indexOrdinal)), tuple, node.Id);
        }
    }

    private void RemoveNodePropertyIndexes(NodeRecord node, NodeTypeRuntime type)
    {
        foreach (var property in type.Properties.Properties)
        {
            if (!property.Indexed) continue;
            if (!node.TryGetProperty(property.Id, out var value)) continue;
            RemoveNodeIndexEntry(new PropertyIndexId(node.PrimaryLabelId, property.Id), new IndexTuple(value), node.Id);
        }

        var indexes = type.Definition.Indexes;
        for (var indexOrdinal = 0; indexOrdinal < indexes.Count; indexOrdinal++)
        {
            var index = indexes[indexOrdinal];
            if (!TryBuildCompositePropertyIndexTuple(type.Properties, index, node.Properties, out var tuple)) continue;
            RemoveNodeIndexEntry(new PropertyIndexId(node.PrimaryLabelId, CompositeConstraintId(indexOrdinal)), tuple, node.Id);
        }
    }

    private void AddRelationshipPropertyIndexes(RelationshipRecord relationship, RelationshipTypeRuntime type)
    {
        foreach (var property in type.Properties.Properties)
        {
            if (!property.Indexed) continue;
            if (!relationship.TryGetProperty(property.Id, out var value)) continue;
            AddRelationshipIndexEntry(new PropertyIndexId(relationship.TypeId, property.Id), new IndexTuple(value), relationship.Id);
        }

        var indexes = type.Definition.Indexes;
        for (var indexOrdinal = 0; indexOrdinal < indexes.Count; indexOrdinal++)
        {
            var index = indexes[indexOrdinal];
            if (!TryBuildCompositePropertyIndexTuple(type.Properties, index, relationship.Properties, out var tuple)) continue;
            AddRelationshipIndexEntry(new PropertyIndexId(relationship.TypeId, CompositeConstraintId(indexOrdinal)), tuple, relationship.Id);
        }
    }

    private void RemoveRelationshipPropertyIndexes(RelationshipRecord relationship, RelationshipTypeRuntime type)
    {
        foreach (var property in type.Properties.Properties)
        {
            if (!property.Indexed) continue;
            if (!relationship.TryGetProperty(property.Id, out var value)) continue;
            RemoveRelationshipIndexEntry(new PropertyIndexId(relationship.TypeId, property.Id), new IndexTuple(value), relationship.Id);
        }

        var indexes = type.Definition.Indexes;
        for (var indexOrdinal = 0; indexOrdinal < indexes.Count; indexOrdinal++)
        {
            var index = indexes[indexOrdinal];
            if (!TryBuildCompositePropertyIndexTuple(type.Properties, index, relationship.Properties, out var tuple)) continue;
            RemoveRelationshipIndexEntry(new PropertyIndexId(relationship.TypeId, CompositeConstraintId(indexOrdinal)), tuple, relationship.Id);
        }
    }

    private void AddNodeIndexEntry(PropertyIndexId indexId, IndexTuple tuple, NodeId nodeId)
    {
        if (!_nodePropertyIndexes.TryGetValue(indexId, out var map)) map = PersistentOrderedMap<IndexTuple, ImmutableHashSet<NodeId>>.Empty;
        var bucket = map.TryGetValue(tuple, out var existing) ? existing : ImmutableHashSet<NodeId>.Empty;
        _nodePropertyIndexes = _nodePropertyIndexes.SetItem(indexId, map.SetItem(tuple, bucket.Add(nodeId)));
    }

    private void RemoveNodeIndexEntry(PropertyIndexId indexId, IndexTuple tuple, NodeId nodeId)
    {
        if (!_nodePropertyIndexes.TryGetValue(indexId, out var map) || !map.TryGetValue(tuple, out var bucket)) return;
        bucket = bucket.Remove(nodeId);
        map = bucket.IsEmpty ? map.Remove(tuple) : map.SetItem(tuple, bucket);
        _nodePropertyIndexes = map.Count == 0 ? _nodePropertyIndexes.Remove(indexId) : _nodePropertyIndexes.SetItem(indexId, map);
    }

    private void AddRelationshipIndexEntry(PropertyIndexId indexId, IndexTuple tuple, RelationshipId relationshipId)
    {
        if (!_relationshipPropertyIndexes.TryGetValue(indexId, out var map)) map = PersistentOrderedMap<IndexTuple, ImmutableHashSet<RelationshipId>>.Empty;
        var bucket = map.TryGetValue(tuple, out var existing) ? existing : ImmutableHashSet<RelationshipId>.Empty;
        _relationshipPropertyIndexes = _relationshipPropertyIndexes.SetItem(indexId, map.SetItem(tuple, bucket.Add(relationshipId)));
    }

    private void RemoveRelationshipIndexEntry(PropertyIndexId indexId, IndexTuple tuple, RelationshipId relationshipId)
    {
        if (!_relationshipPropertyIndexes.TryGetValue(indexId, out var map) || !map.TryGetValue(tuple, out var bucket)) return;
        bucket = bucket.Remove(relationshipId);
        map = bucket.IsEmpty ? map.Remove(tuple) : map.SetItem(tuple, bucket);
        _relationshipPropertyIndexes = map.Count == 0 ? _relationshipPropertyIndexes.Remove(indexId) : _relationshipPropertyIndexes.SetItem(indexId, map);
    }

    /// <summary>
    /// Builds a composite property-index tuple. Entries participate when the first (leftmost) indexed property is
    /// present; missing trailing properties use the low null sentinel so leftmost-prefix scans include them.
    /// </summary>
    private static bool TryBuildCompositePropertyIndexTuple(
        PropertySetRuntime properties,
        BraidDB.Mapping.IndexDefinition index,
        IReadOnlyDictionary<int, GraphValue> entityProperties,
        out IndexTuple tuple)
    {
        if (index.PropertyNames.Count == 0 || !properties.ByName.TryGetValue(index.PropertyNames[0], out var firstPropertyId)
            || !entityProperties.ContainsKey(firstPropertyId))
        {
            tuple = default;
            return false;
        }

        var values = new GraphValue[index.PropertyNames.Count];
        for (var i = 0; i < index.PropertyNames.Count; i++)
        {
            if (properties.ByName.TryGetValue(index.PropertyNames[i], out var propertyId)
                && entityProperties.TryGetValue(propertyId, out var value))
                values[i] = value;
            else
                values[i] = default;
        }

        tuple = new IndexTuple(values);
        return true;
    }

    private static int CompositeConstraintId(int indexOrdinal) => -(indexOrdinal + 1);

    private static bool TryBuildIndexTuple(
        PropertySetRuntime properties,
        BraidDB.Mapping.IndexDefinition index,
        IReadOnlyDictionary<int, GraphValue> entityProperties,
        out GraphValue[] values)
    {
        values = new GraphValue[index.PropertyNames.Count];
        for (var i = 0; i < index.PropertyNames.Count; i++)
        {
            if (!properties.ByName.TryGetValue(index.PropertyNames[i], out var propertyId)
                || !entityProperties.TryGetValue(propertyId, out values[i]))
                return false;
        }

        return true;
    }

    private static void AddLabelNode(ref ImmutableDictionary<int, ImmutableHashSet<NodeId>> map, int labelId, NodeId nodeId)
    {
        var set = map.TryGetValue(labelId, out var existing) ? existing : ImmutableHashSet<NodeId>.Empty;
        map = map.SetItem(labelId, set.Add(nodeId));
    }

    private static void RemoveLabelNode(ref ImmutableDictionary<int, ImmutableHashSet<NodeId>> map, int labelId, NodeId nodeId)
    {
        if (!map.TryGetValue(labelId, out var set)) return;
        set = set.Remove(nodeId);
        map = set.IsEmpty ? map.Remove(labelId) : map.SetItem(labelId, set);
    }

    private static void AddRelationshipToType(ref ImmutableDictionary<int, ImmutableHashSet<RelationshipId>> map, int typeId, RelationshipId relationshipId)
    {
        var set = map.TryGetValue(typeId, out var existing) ? existing : ImmutableHashSet<RelationshipId>.Empty;
        map = map.SetItem(typeId, set.Add(relationshipId));
    }

    private static void RemoveRelationshipFromType(ref ImmutableDictionary<int, ImmutableHashSet<RelationshipId>> map, int typeId, RelationshipId relationshipId)
    {
        if (!map.TryGetValue(typeId, out var set)) return;
        set = set.Remove(relationshipId);
        map = set.IsEmpty ? map.Remove(typeId) : map.SetItem(typeId, set);
    }

    private static void AddAdjacency(ref ImmutableDictionary<NodeId, ImmutableHashSet<RelationshipId>> map, NodeId nodeId, RelationshipId relationshipId)
    {
        var set = map.TryGetValue(nodeId, out var existing) ? existing : ImmutableHashSet<RelationshipId>.Empty;
        map = map.SetItem(nodeId, set.Add(relationshipId));
    }

    private static void RemoveAdjacency(ref ImmutableDictionary<NodeId, ImmutableHashSet<RelationshipId>> map, NodeId nodeId, RelationshipId relationshipId)
    {
        if (!map.TryGetValue(nodeId, out var set)) return;
        set = set.Remove(relationshipId);
        map = set.IsEmpty ? map.Remove(nodeId) : map.SetItem(nodeId, set);
    }

    private readonly struct UniqueConstraintKey : IEquatable<UniqueConstraintKey>
    {
        private readonly int _typeId;
        private readonly int _constraintId;
        private readonly GraphKey _key;

        public UniqueConstraintKey(int typeId, int constraintId, GraphKey key)
        {
            _typeId = typeId;
            _constraintId = constraintId;
            _key = key;
        }

        public int TypeId => _typeId;
        public int ConstraintId => _constraintId;

        public bool Equals(UniqueConstraintKey other)
            => _typeId == other._typeId && _constraintId == other._constraintId && _key.Equals(other._key);

        public override bool Equals(object? obj) => obj is UniqueConstraintKey other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(_typeId, _constraintId, _key.GetHashCode());
    }

    private readonly struct GraphKey : IEquatable<GraphKey>
    {
        private readonly GraphValue[] _values;
        private readonly int _hash;

        public GraphKey(IReadOnlyList<GraphValue> values)
        {
            _values = values as GraphValue[] ?? values.ToArray();
            var hash = new HashCode();
            hash.Add(_values.Length);
            foreach (var value in _values) hash.Add(value);
            _hash = hash.ToHashCode();
        }

        public bool Equals(GraphKey other)
        {
            if (_values.Length != other._values.Length) return false;
            for (var i = 0; i < _values.Length; i++)
            {
                if (!_values[i].Equals(other._values[i])) return false;
            }

            return true;
        }

        public override bool Equals(object? obj) => obj is GraphKey other && Equals(other);

        public override int GetHashCode() => _hash;
    }
}
