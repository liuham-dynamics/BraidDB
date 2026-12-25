using System.Collections.ObjectModel;
using BraidDB.Internal;
using BraidDB.Values;

namespace BraidDB.Model;

/// <summary>In-memory graph data validation model.</summary>
internal interface IAdjacencyIndex
{
    IReadOnlyList<RelationshipId> GetOutgoing(NodeId nodeId, int? typeId = null);
    IReadOnlyList<RelationshipId> GetIncoming(NodeId nodeId, int? typeId = null);
}

/// <summary>Immutable-ish node record handed between the store, transactions, and versioning layers.</summary>
internal sealed class NodeRecord
{
    private readonly int[] _labelIds;
    private readonly ReadOnlyCollection<int> _labelIdsView;
    private readonly Dictionary<int, GraphValue> _properties;
    private readonly ReadOnlyDictionary<int, GraphValue> _propertiesView;

    public NodeRecord(NodeId id, long versionLsn, IEnumerable<int> labelIds, IReadOnlyDictionary<int, GraphValue>? properties = null, int primaryLabelId = 0)
    {
        if (id.IsNone) throw new ArgumentException("Node id must not be none.", nameof(id));
        ArgumentOutOfRangeException.ThrowIfNegative(versionLsn);
        ArgumentNullException.ThrowIfNull(labelIds);
        ArgumentOutOfRangeException.ThrowIfNegative(primaryLabelId);

        var labels = labelIds.Distinct().OrderBy(id => id).ToArray();
        if (labels.Any(label => label <= 0)) throw new ArgumentException("Label ids must be positive.", nameof(labelIds));

        var props = properties is null ? new Dictionary<int, GraphValue>() : new Dictionary<int, GraphValue>(properties);
        if (props.Keys.Any(key => key <= 0)) throw new ArgumentException("Property keys must be positive.", nameof(properties));

        Id = id;
        VersionLsn = versionLsn;
        PrimaryLabelId = primaryLabelId;
        _labelIds = labels;
        _labelIdsView = Array.AsReadOnly(labels);
        _properties = props;
        _propertiesView = new ReadOnlyDictionary<int, GraphValue>(props);
    }

    public NodeId Id { get; }
    public long VersionLsn { get; }
    /// <summary>Dictionary id of the mapped primary label, or 0 for untyped records.</summary>
    public int PrimaryLabelId { get; }
    public IReadOnlyList<int> LabelIds => _labelIdsView;
    public IReadOnlyDictionary<int, GraphValue> Properties => _propertiesView;

    public bool HasLabel(int labelId) => Array.BinarySearch(_labelIds, labelId) >= 0;

    public bool TryGetProperty(int propertyKeyId, out GraphValue value) => _properties.TryGetValue(propertyKeyId, out value);

    public NodeRecord WithVersion(long versionLsn) => new(Id, versionLsn, _labelIds, _properties, PrimaryLabelId);

    public NodeRecord WithAddedLabel(int labelId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(labelId);
        if (HasLabel(labelId)) return this;
        return new NodeRecord(Id, VersionLsn, _labelIds.Append(labelId), _properties, PrimaryLabelId);
    }

    public NodeRecord WithRemovedLabel(int labelId)
    {
        if (!HasLabel(labelId)) return this;
        return new NodeRecord(Id, VersionLsn, _labelIds.Where(existing => existing != labelId), _properties, PrimaryLabelId);
    }

    public NodeRecord WithProperty(int propertyKeyId, GraphValue value)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(propertyKeyId);
        var props = new Dictionary<int, GraphValue>(_properties) { [propertyKeyId] = value };
        return new NodeRecord(Id, VersionLsn, _labelIds, props, PrimaryLabelId);
    }

    public NodeRecord WithoutProperty(int propertyKeyId)
    {
        if (!_properties.ContainsKey(propertyKeyId)) return this;
        var props = new Dictionary<int, GraphValue>(_properties);
        props.Remove(propertyKeyId);
        return new NodeRecord(Id, VersionLsn, _labelIds, props, PrimaryLabelId);
    }
}

/// <summary>Immutable-ish directed relationship record. Parallel edges and self-loops are valid.</summary>
internal sealed class RelationshipRecord
{
    private readonly Dictionary<int, GraphValue> _properties;
    private readonly ReadOnlyDictionary<int, GraphValue> _propertiesView;

    public RelationshipRecord(RelationshipId id, long versionLsn, int typeId, NodeId source, NodeId target, IReadOnlyDictionary<int, GraphValue>? properties = null)
    {
        if (id.IsNone) throw new ArgumentException("Relationship id must not be none.", nameof(id));
        ArgumentOutOfRangeException.ThrowIfNegative(versionLsn);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(typeId);
        if (source.IsNone || target.IsNone) throw new ArgumentException("Relationship endpoints must not be none.");
        var props = properties is null ? new Dictionary<int, GraphValue>() : new Dictionary<int, GraphValue>(properties);
        if (props.Keys.Any(key => key <= 0)) throw new ArgumentException("Property keys must be positive.", nameof(properties));

        Id = id;
        VersionLsn = versionLsn;
        TypeId = typeId;
        Source = source;
        Target = target;
        _properties = props;
        _propertiesView = new ReadOnlyDictionary<int, GraphValue>(props);
    }

    public RelationshipId Id { get; }
    public long VersionLsn { get; }
    public int TypeId { get; }
    public NodeId Source { get; }
    public NodeId Target { get; }
    public IReadOnlyDictionary<int, GraphValue> Properties => _propertiesView;

    public bool TryGetProperty(int propertyKeyId, out GraphValue value) => _properties.TryGetValue(propertyKeyId, out value);

    public RelationshipRecord WithVersion(long versionLsn) => new(Id, versionLsn, TypeId, Source, Target, _properties);

    public RelationshipRecord WithProperty(int propertyKeyId, GraphValue value)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(propertyKeyId);
        var props = new Dictionary<int, GraphValue>(_properties) { [propertyKeyId] = value };
        return new RelationshipRecord(Id, VersionLsn, TypeId, Source, Target, props);
    }

    public RelationshipRecord WithoutProperty(int propertyKeyId)
    {
        if (!_properties.ContainsKey(propertyKeyId)) return this;
        var props = new Dictionary<int, GraphValue>(_properties);
        props.Remove(propertyKeyId);
        return new RelationshipRecord(Id, VersionLsn, TypeId, Source, Target, props);
    }
}

/// <summary>
/// In-memory graph data with validation invariants: unique IDs, existing endpoints, directed adjacency,
/// parallel relationships, self-loops, and restrict/detach node deletion.
/// </summary>
internal sealed class GraphData : IAdjacencyIndex
{
    private readonly Dictionary<NodeId, NodeRecord> _nodes = new();
    private readonly Dictionary<RelationshipId, RelationshipRecord> _relationships = new();
    private readonly Dictionary<NodeId, HashSet<RelationshipId>> _outgoing = new();
    private readonly Dictionary<NodeId, HashSet<RelationshipId>> _incoming = new();

    public int NodeCount => _nodes.Count;
    public int RelationshipCount => _relationships.Count;
    public IReadOnlyDictionary<NodeId, NodeRecord> Nodes => _nodes;
    public IReadOnlyDictionary<RelationshipId, RelationshipRecord> Relationships => _relationships;

    public bool TryGetNode(NodeId id, out NodeRecord? node) => _nodes.TryGetValue(id, out node);

    public bool TryGetRelationship(RelationshipId id, out RelationshipRecord? relationship) => _relationships.TryGetValue(id, out relationship);

    public void AddNode(NodeRecord node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (!_nodes.TryAdd(node.Id, node))
            throw new InvalidOperationException($"Node {node.Id.Value} already exists.");
        _outgoing[node.Id] = [];
        _incoming[node.Id] = [];
    }

    public void ReplaceNode(NodeRecord node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (!_nodes.ContainsKey(node.Id))
            throw new InvalidOperationException($"Node {node.Id.Value} does not exist.");
        _nodes[node.Id] = node;
    }

    public void AddRelationship(RelationshipRecord relationship)
    {
        ArgumentNullException.ThrowIfNull(relationship);
        if (!_nodes.ContainsKey(relationship.Source) || !_nodes.ContainsKey(relationship.Target))
            throw new InvalidOperationException($"Relationship {relationship.Id.Value} references a missing endpoint.");
        if (!_relationships.TryAdd(relationship.Id, relationship))
            throw new InvalidOperationException($"Relationship {relationship.Id.Value} already exists.");

        _outgoing[relationship.Source].Add(relationship.Id);
        _incoming[relationship.Target].Add(relationship.Id);
    }

    public void ReplaceRelationship(RelationshipRecord relationship)
    {
        ArgumentNullException.ThrowIfNull(relationship);
        if (!_relationships.TryGetValue(relationship.Id, out var existing))
            throw new InvalidOperationException($"Relationship {relationship.Id.Value} does not exist.");
        if (!_nodes.ContainsKey(relationship.Source) || !_nodes.ContainsKey(relationship.Target))
            throw new InvalidOperationException($"Relationship {relationship.Id.Value} references a missing endpoint.");

        _outgoing[existing.Source].Remove(existing.Id);
        _incoming[existing.Target].Remove(existing.Id);
        _relationships[relationship.Id] = relationship;
        _outgoing[relationship.Source].Add(relationship.Id);
        _incoming[relationship.Target].Add(relationship.Id);
    }

    public bool RemoveRelationship(RelationshipId id)
    {
        if (!_relationships.Remove(id, out var existing)) return false;
        _outgoing[existing.Source].Remove(id);
        _incoming[existing.Target].Remove(id);
        return true;
    }

    /// <summary>Removes a node; relationships must be removed first unless <paramref name="detach"/> is true.</summary>
    public bool RemoveNode(NodeId id, bool detach = false)
    {
        if (!_nodes.ContainsKey(id)) return false;
        var incident = _outgoing[id].Concat(_incoming[id]).Distinct().ToArray();
        if (incident.Length > 0 && !detach)
            throw new InvalidOperationException($"Node {id.Value} has {incident.Length} incident relationship(s); remove them or use detach.");
        foreach (var relationshipId in incident) RemoveRelationship(relationshipId);
        _outgoing.Remove(id);
        _incoming.Remove(id);
        _nodes.Remove(id);
        return true;
    }

    public IReadOnlyList<RelationshipId> GetOutgoing(NodeId nodeId, int? typeId = null)
        => GetAdjacent(_outgoing, nodeId, typeId);

    public IReadOnlyList<RelationshipId> GetIncoming(NodeId nodeId, int? typeId = null)
        => GetAdjacent(_incoming, nodeId, typeId);

    private RelationshipId[] GetAdjacent(Dictionary<NodeId, HashSet<RelationshipId>> map, NodeId nodeId, int? typeId)
    {
        if (!map.TryGetValue(nodeId, out var ids) || ids.Count == 0) return [];
        return ids
            .Select(id => _relationships[id])
            .Where(relationship => typeId is null || relationship.TypeId == typeId.Value)
            .OrderBy(relationship => relationship.Id.Value)
            .Select(relationship => relationship.Id)
            .ToArray();
    }
}
