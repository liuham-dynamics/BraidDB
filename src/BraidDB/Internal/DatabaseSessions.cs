using BraidDB.Internal.Query;
using BraidDB.Internal.Storage;
using BraidDB.Model;
using BraidDB.Values;

namespace BraidDB.Internal;

/// <summary>Internal dynamic write/read bridge used by the optional BraidDB.Query text package.</summary>
internal interface ITextSession : IQuerySource
{
    bool IsReadOnly { get; }
    NodeId CreateTextNode(string[] labels, IReadOnlyDictionary<string, GraphValue> properties);
    RelationshipId CreateTextRelationship(string type, NodeId source, NodeId target, IReadOnlyDictionary<string, GraphValue> properties);
    void SetTextNodeProperty(NodeId nodeId, string property, GraphValue value);
    void RemoveTextNodeProperty(NodeId nodeId, string property);
    void SetTextRelationshipProperty(RelationshipId relationshipId, string property, GraphValue value);
    void RemoveTextRelationshipProperty(RelationshipId relationshipId, string property);
    void AddTextLabel(NodeId nodeId, string label);
    void RemoveTextLabel(NodeId nodeId, string label);
    void DeleteTextRelationship(RelationshipId relationshipId);
    void DeleteTextNode(NodeId nodeId, bool detach);
}

internal sealed class ReadSession : IReadSession, IQuerySource, ITextSession
{
    private readonly BraidDatabase _database;
    private readonly GraphSnapshot _snapshot;
    private int _disposed;

    public ReadSession(BraidDatabase database, GraphSnapshot snapshot)
    {
        _database = database;
        _snapshot = snapshot;
    }

    public long VisibleVersion => _snapshot.Version;

    public ValueTask<TNode?> GetAsync<TNode>(Guid key, CancellationToken cancellationToken = default) where TNode : class
        => GetCore<TNode>(key, cancellationToken);

    public ValueTask<TNode?> GetAsync<TNode>(string key, CancellationToken cancellationToken = default) where TNode : class
        => GetCore<TNode>(key, cancellationToken);

    public ValueTask<TNode?> GetAsync<TNode>(int key, CancellationToken cancellationToken = default) where TNode : class
        => GetCore<TNode>(key, cancellationToken);

    public ValueTask<TNode?> GetAsync<TNode>(long key, CancellationToken cancellationToken = default) where TNode : class
        => GetCore<TNode>(key, cancellationToken);

    public GraphQuery<TNode, object> From<TNode>() where TNode : class
    {
        EnsureOpen();
        return GraphQuery<TNode, object>.Start<TNode>(this);
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        return default;
    }

    private ValueTask<TNode?> GetCore<TNode>(object key, CancellationToken cancellationToken) where TNode : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureOpen();
        var type = _snapshot.Runtime.GetNodeType(typeof(TNode));
        var keyValue = EntityMapping.KeyValueFromObject(type.KeyProperty, key);
        return new ValueTask<TNode?>(EntityMapping.HydrateByKey<TNode>(_snapshot, keyValue));
    }

    private void EnsureOpen() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    GraphSnapshot IQuerySource.GetQuerySnapshot()
    {
        EnsureOpen();
        return _snapshot;
    }

    ModelRuntime IQuerySource.Runtime => _snapshot.Runtime;

    int IQuerySource.MaxExpansionDepth => _database.Options.MaxExpansionDepth;

    string IQuerySource.ModelFingerprint => _snapshot.Runtime.Model?.Fingerprint ?? "none";

    bool ITextSession.IsReadOnly => true;

    NodeId ITextSession.CreateTextNode(string[] labels, IReadOnlyDictionary<string, GraphValue> properties)
        => throw TextReadOnly();

    RelationshipId ITextSession.CreateTextRelationship(string type, NodeId source, NodeId target, IReadOnlyDictionary<string, GraphValue> properties)
        => throw TextReadOnly();

    void ITextSession.SetTextNodeProperty(NodeId nodeId, string property, GraphValue value) => throw TextReadOnly();
    void ITextSession.RemoveTextNodeProperty(NodeId nodeId, string property) => throw TextReadOnly();
    void ITextSession.SetTextRelationshipProperty(RelationshipId relationshipId, string property, GraphValue value) => throw TextReadOnly();
    void ITextSession.RemoveTextRelationshipProperty(RelationshipId relationshipId, string property) => throw TextReadOnly();
    void ITextSession.AddTextLabel(NodeId nodeId, string label) => throw TextReadOnly();
    void ITextSession.RemoveTextLabel(NodeId nodeId, string label) => throw TextReadOnly();
    void ITextSession.DeleteTextRelationship(RelationshipId relationshipId) => throw TextReadOnly();
    void ITextSession.DeleteTextNode(NodeId nodeId, bool detach) => throw TextReadOnly();

    private static UnsupportedFeatureException TextReadOnly()
        => new("BRAID-STOR-005", "The session is read-only; text write statements are not allowed.");
}

internal sealed class WriteSession : IWriteSession, IQuerySource, ITextSession
{
    private readonly BraidDatabase _database;
    private readonly ModelRuntime _runtime;
    private readonly long _targetVersion;
    private readonly long _baseVersion;
    private readonly List<WalRecord> _pendingRecords = new();
    private GraphSnapshot _draft;
    private bool _completed;

    public WriteSession(BraidDatabase database, GraphSnapshot draft, long targetVersion, long baseVersion)
    {
        _database = database;
        _runtime = draft.Runtime;
        _draft = draft;
        _targetVersion = targetVersion;
        _baseVersion = baseVersion;
    }

    public long VisibleVersion => _baseVersion;

    public ValueTask<TNode?> GetAsync<TNode>(Guid key, CancellationToken cancellationToken = default) where TNode : class
        => GuardedGet<TNode>(key, cancellationToken);

    public ValueTask<TNode?> GetAsync<TNode>(string key, CancellationToken cancellationToken = default) where TNode : class
        => GuardedGet<TNode>(key, cancellationToken);

    public ValueTask<TNode?> GetAsync<TNode>(int key, CancellationToken cancellationToken = default) where TNode : class
        => GuardedGet<TNode>(key, cancellationToken);

    public ValueTask<TNode?> GetAsync<TNode>(long key, CancellationToken cancellationToken = default) where TNode : class
        => GuardedGet<TNode>(key, cancellationToken);

    public GraphQuery<TNode, object> From<TNode>() where TNode : class
    {
        EnsureActive();
        return GraphQuery<TNode, object>.Start<TNode>(this);
    }

    public ValueTask<NodeHandle> AddAsync<TNode>(TNode entity, params string[] additionalLabels) where TNode : class
        => AddAsync(entity, CancellationToken.None, additionalLabels);

    public ValueTask<NodeHandle> AddAsync<TNode>(TNode entity, CancellationToken cancellationToken, params string[] additionalLabels) where TNode : class
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureActive();
            return new ValueTask<NodeHandle>(AddNodeCore(_draft, entity, additionalLabels, _pendingRecords));
        }
        catch (OperationCanceledException)
        {
            Abort();
            throw;
        }
    }

    public ValueTask<IReadOnlyList<NodeHandle>> AddRangeAsync<TNode>(IEnumerable<TNode> entities, params string[] additionalLabels) where TNode : class
        => AddRangeAsync(entities, CancellationToken.None, additionalLabels);

    public ValueTask<IReadOnlyList<NodeHandle>> AddRangeAsync<TNode>(IEnumerable<TNode> entities, CancellationToken cancellationToken, params string[] additionalLabels) where TNode : class
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureActive();
            ArgumentNullException.ThrowIfNull(entities);
            ArgumentNullException.ThrowIfNull(additionalLabels);
            var items = entities.ToList();
            var batch = _draft.Clone();
            var batchRecords = new List<WalRecord>();
            var handles = new List<NodeHandle>(items.Count);
            foreach (var entity in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                handles.Add(AddNodeCore(batch, entity, additionalLabels, batchRecords));
            }

            _pendingRecords.AddRange(batchRecords);
            _draft = batch;
            return new ValueTask<IReadOnlyList<NodeHandle>>(handles);
        }
        catch (OperationCanceledException)
        {
            Abort();
            throw;
        }
    }

    public ValueTask<RelationshipHandle<TEdge>> RelateAsync<TFrom, TEdge, TTo>(TFrom source, TTo target, TEdge edge, CancellationToken cancellationToken = default)
        where TFrom : class
        where TEdge : class, IRelationship<TFrom, TTo>
        where TTo : class
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureActive();
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(target);
            ArgumentNullException.ThrowIfNull(edge);
            var relationshipType = _runtime.GetRelationshipType(typeof(TEdge));
            if (relationshipType.SourceClrType != typeof(TFrom) || relationshipType.TargetClrType != typeof(TTo))
            {
                throw new GraphMappingException(
                    "BRAID-MAP-061",
                    $"Relationship type '{relationshipType.Type}' maps '{relationshipType.SourceClrType.Name}' -> '{relationshipType.TargetClrType.Name}', not '{typeof(TFrom).Name}' -> '{typeof(TTo).Name}'.");
            }

            var sourceType = _runtime.GetNodeType(typeof(TFrom));
            var targetType = _runtime.GetNodeType(typeof(TTo));
            var sourceId = ResolveEndpoint(sourceType, source, "source");
            var targetId = ResolveEndpoint(targetType, target, "target");
            var properties = EntityMapping.Extract(relationshipType.Mapper, edge, relationshipType.Properties, relationshipType.DisplayName);
            GraphValue? key = null;
            if (relationshipType.KeyProperty is not null) key = EntityMapping.RequireRelationshipKey(relationshipType, properties);
            ValidateRelationshipForWrite(_draft, relationshipType, key, properties, exclude: null);
            var relationshipId = _draft.AllocateRelationshipId();
            var relationshipRecord = new RelationshipRecord(relationshipId, _targetVersion, relationshipType.TypeId, sourceId, targetId, properties);
            _draft.AddRelationship(relationshipRecord);
            _pendingRecords.Add(new WalPutRelationshipRecord(relationshipRecord));
            return new ValueTask<RelationshipHandle<TEdge>>(new RelationshipHandle<TEdge>(relationshipId));
        }
        catch (OperationCanceledException)
        {
            Abort();
            throw;
        }
    }

    public ValueTask UpdateAsync<TNode>(TNode entity, CancellationToken cancellationToken = default) where TNode : class
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureActive();
            ArgumentNullException.ThrowIfNull(entity);
            var type = _runtime.GetNodeType(typeof(TNode));
            var properties = EntityMapping.Extract(type.Mapper, entity, type.Properties, type.DisplayName);
            var key = EntityMapping.RequireNodeKey(type, properties);
            if (!_draft.TryGetNodeIdByKey(type.PrimaryLabelId, key, out var nodeId) || !_draft.TryGetNode(nodeId, out var existing))
                throw new KeyMutationException("BRAID-CONSTRAINT-021", $"{type.DisplayName}: no node exists with the supplied key; external keys are immutable (delete and re-add to change a key).");
            UpdateNodeCore(type, existing, properties, key);
            return default;
        }
        catch (OperationCanceledException)
        {
            Abort();
            throw;
        }
    }

    public ValueTask UpdateAsync<TNode>(NodeHandle handle, TNode entity, CancellationToken cancellationToken = default) where TNode : class
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureActive();
            ArgumentNullException.ThrowIfNull(entity);
            if (handle.IsNone) throw new ArgumentException("Node handle must not be none.", nameof(handle));
            var type = _runtime.GetNodeType(typeof(TNode));
            if (!_draft.TryGetNode(handle.Id, out var existing))
                throw new ConstraintViolationException("BRAID-CONSTRAINT-006", $"{type.DisplayName}: node handle was not found.");
            if (existing.PrimaryLabelId != type.PrimaryLabelId)
                throw new ModelValidationException("BRAID-MODEL-010", $"Node handle refers to a different node type than '{type.Label}'.");
            var properties = EntityMapping.Extract(type.Mapper, entity, type.Properties, type.DisplayName);
            var key = EntityMapping.RequireNodeKey(type, properties);
            if (!existing.TryGetProperty(type.KeyProperty.Id, out var storedKey) || !storedKey.Equals(key))
                throw new KeyMutationException("BRAID-CONSTRAINT-022", $"{type.DisplayName}: external key property '{type.KeyProperty.Name}' cannot be changed; delete and re-add the node.");
            UpdateNodeCore(type, existing, properties, key);
            return default;
        }
        catch (OperationCanceledException)
        {
            Abort();
            throw;
        }
    }

    public ValueTask UpdateAsync<TEdge>(RelationshipHandle<TEdge> handle, TEdge edge, CancellationToken cancellationToken = default) where TEdge : class
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureActive();
            ArgumentNullException.ThrowIfNull(edge);
            if (handle.IsNone) throw new ArgumentException("Relationship handle must not be none.", nameof(handle));
            var relationshipType = _runtime.GetRelationshipType(typeof(TEdge));
            if (!_draft.TryGetRelationship(handle.Id, out var existing) || existing.TypeId != relationshipType.TypeId)
                throw new ConstraintViolationException("BRAID-CONSTRAINT-006", $"{relationshipType.DisplayName}: relationship handle was not found.");
            var properties = EntityMapping.Extract(relationshipType.Mapper, edge, relationshipType.Properties, relationshipType.DisplayName);
            GraphValue? key = null;
            if (relationshipType.KeyProperty is not null)
            {
                key = EntityMapping.RequireRelationshipKey(relationshipType, properties);
                if (!existing.TryGetProperty(relationshipType.KeyProperty.Id, out var storedKey) || !storedKey.Equals(key.Value))
                    throw new KeyMutationException("BRAID-CONSTRAINT-022", $"{relationshipType.DisplayName}: external key property '{relationshipType.KeyProperty.Name}' cannot be changed; delete and re-create the relationship.");
            }

            var merged = MergeMappedProperties(existing.Properties, properties, relationshipType.Properties);
            ValidateRelationshipForWrite(_draft, relationshipType, key, merged, existing.Id);
            var updatedRelationship = new RelationshipRecord(existing.Id, _targetVersion, existing.TypeId, existing.Source, existing.Target, merged);
            _draft.ReplaceRelationship(updatedRelationship);
            _pendingRecords.Add(new WalPutRelationshipRecord(updatedRelationship));
            return default;
        }
        catch (OperationCanceledException)
        {
            Abort();
            throw;
        }
    }

    public ValueTask DeleteAsync<TNode>(Guid key, DeleteMode mode = DeleteMode.Restrict, bool throwIfMissing = false, CancellationToken cancellationToken = default) where TNode : class
        => GuardedDeleteNode<TNode>(key, mode, throwIfMissing, cancellationToken);

    public ValueTask DeleteAsync<TNode>(string key, DeleteMode mode = DeleteMode.Restrict, bool throwIfMissing = false, CancellationToken cancellationToken = default) where TNode : class
        => GuardedDeleteNode<TNode>(key, mode, throwIfMissing, cancellationToken);

    public ValueTask DeleteAsync<TNode>(int key, DeleteMode mode = DeleteMode.Restrict, bool throwIfMissing = false, CancellationToken cancellationToken = default) where TNode : class
        => GuardedDeleteNode<TNode>(key, mode, throwIfMissing, cancellationToken);

    public ValueTask DeleteAsync<TNode>(long key, DeleteMode mode = DeleteMode.Restrict, bool throwIfMissing = false, CancellationToken cancellationToken = default) where TNode : class
        => GuardedDeleteNode<TNode>(key, mode, throwIfMissing, cancellationToken);

    public ValueTask DeleteAsync<TEdge>(RelationshipHandle<TEdge> handle, bool throwIfMissing = false, CancellationToken cancellationToken = default) where TEdge : class
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureActive();
            var relationshipType = _runtime.GetRelationshipType(typeof(TEdge));
            if (handle.IsNone || !_draft.TryGetRelationship(handle.Id, out var existing) || existing.TypeId != relationshipType.TypeId)
            {
                if (throwIfMissing) throw new ConstraintViolationException("BRAID-CONSTRAINT-006", $"{relationshipType.DisplayName}: relationship handle was not found.");
                return default;
            }

            _draft.RemoveRelationship(existing.Id);
            _pendingRecords.Add(new WalDeleteRelationshipRecord(existing.Id));
            return default;
        }
        catch (OperationCanceledException)
        {
            Abort();
            throw;
        }
    }

    public ValueTask DeleteAsync<TEdge, TKey>(TKey key, bool throwIfMissing = false, CancellationToken cancellationToken = default) where TEdge : class
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureActive();
            var relationshipType = _runtime.GetRelationshipType(typeof(TEdge));
            if (relationshipType.KeyProperty is null)
                throw new ConstraintViolationException("BRAID-CONSTRAINT-009", $"{relationshipType.DisplayName} does not declare an external key; delete using its RelationshipHandle.");
            var keyValue = EntityMapping.KeyValueFromObject(relationshipType.KeyProperty, key);
            if (!_draft.TryGetRelationshipIdByKey(relationshipType.TypeId, keyValue, out var relationshipId))
            {
                if (throwIfMissing) throw new ConstraintViolationException("BRAID-CONSTRAINT-006", $"{relationshipType.DisplayName}: relationship with the supplied key was not found.");
                return default;
            }

            _draft.RemoveRelationship(relationshipId);
            _pendingRecords.Add(new WalDeleteRelationshipRecord(relationshipId));
            return default;
        }
        catch (OperationCanceledException)
        {
            Abort();
            throw;
        }
    }

    public ValueTask AddLabelAsync<TNode>(Guid key, string label, CancellationToken cancellationToken = default) where TNode : class
        => GuardedChangeLabel<TNode>(key, label, add: true, cancellationToken);

    public ValueTask AddLabelAsync<TNode>(string key, string label, CancellationToken cancellationToken = default) where TNode : class
        => GuardedChangeLabel<TNode>(key, label, add: true, cancellationToken);

    public ValueTask AddLabelAsync<TNode>(int key, string label, CancellationToken cancellationToken = default) where TNode : class
        => GuardedChangeLabel<TNode>(key, label, add: true, cancellationToken);

    public ValueTask AddLabelAsync<TNode>(long key, string label, CancellationToken cancellationToken = default) where TNode : class
        => GuardedChangeLabel<TNode>(key, label, add: true, cancellationToken);

    public ValueTask RemoveLabelAsync<TNode>(Guid key, string label, CancellationToken cancellationToken = default) where TNode : class
        => GuardedChangeLabel<TNode>(key, label, add: false, cancellationToken);

    public ValueTask RemoveLabelAsync<TNode>(string key, string label, CancellationToken cancellationToken = default) where TNode : class
        => GuardedChangeLabel<TNode>(key, label, add: false, cancellationToken);

    public ValueTask RemoveLabelAsync<TNode>(int key, string label, CancellationToken cancellationToken = default) where TNode : class
        => GuardedChangeLabel<TNode>(key, label, add: false, cancellationToken);

    public ValueTask RemoveLabelAsync<TNode>(long key, string label, CancellationToken cancellationToken = default) where TNode : class
        => GuardedChangeLabel<TNode>(key, label, add: false, cancellationToken);

    public async ValueTask CommitAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureActive();
        }
        catch (OperationCanceledException)
        {
            Abort();
            throw;
        }

        _draft.SetVersion(_targetVersion);
        var ticketReleased = false;
        try
        {
            await _database.PublishCommittedAsync(_draft, _targetVersion, _pendingRecords, () => ticketReleased = true, cancellationToken).ConfigureAwait(false);
            _completed = true;
        }
        catch
        {
            if (ticketReleased) _completed = true;
            else Abort();
            throw;
        }
    }

    public ValueTask RollbackAsync(CancellationToken cancellationToken = default)
    {
        Abort();
        return default;
    }

    public ValueTask DisposeAsync()
    {
        Abort();
        return default;
    }

    private NodeHandle AddNodeCore<TNode>(GraphSnapshot draft, TNode entity, string[] additionalLabels, List<WalRecord> records) where TNode : class
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(additionalLabels);
        var type = _runtime.GetNodeType(typeof(TNode));
        var properties = EntityMapping.Extract(type.Mapper, entity, type.Properties, type.DisplayName);
        var key = EntityMapping.RequireNodeKey(type, properties);
        ValidateNodeForWrite(draft, type, key, properties, exclude: null);
        var labels = ResolveNodeLabels(type, additionalLabels);
        var nodeId = draft.AllocateNodeId();
        var record = new NodeRecord(nodeId, _targetVersion, labels, properties, type.PrimaryLabelId);
        draft.AddNode(record);
        records.Add(new WalPutNodeRecord(record));
        return new NodeHandle(nodeId);
    }

    private void UpdateNodeCore(NodeTypeRuntime type, NodeRecord existing, Dictionary<int, GraphValue> newProperties, GraphValue key)
    {
        var merged = MergeMappedProperties(existing.Properties, newProperties, type.Properties);
        ValidateNodeForWrite(_draft, type, key, merged, existing.Id);
        var labels = existing.LabelIds.Concat(type.StaticLabelIds).Distinct().ToArray();
        var updatedNode = new NodeRecord(existing.Id, _targetVersion, labels, merged, existing.PrimaryLabelId);
        _draft.ReplaceNode(updatedNode);
        _pendingRecords.Add(new WalPutNodeRecord(updatedNode));
    }

    private static Dictionary<int, GraphValue> MergeMappedProperties(
        IReadOnlyDictionary<int, GraphValue> existing,
        Dictionary<int, GraphValue> replacement,
        PropertySetRuntime mappedProperties)
    {
        var merged = new Dictionary<int, GraphValue>(existing);
        foreach (var property in mappedProperties.Properties)
        {
            if (replacement.TryGetValue(property.Id, out var value)) merged[property.Id] = value;
            else merged.Remove(property.Id);
        }

        return merged;
    }

    private NodeId ResolveEndpoint<TNode>(NodeTypeRuntime type, TNode entity, string role) where TNode : class
    {
        var properties = EntityMapping.Extract(type.Mapper, entity, type.Properties, type.DisplayName);
        var key = EntityMapping.RequireNodeKey(type, properties);
        if (!_draft.TryGetNodeIdByKey(type.PrimaryLabelId, key, out var nodeId) || !_draft.TryGetNode(nodeId, out _))
            throw new ConstraintViolationException("BRAID-CONSTRAINT-007", $"{type.DisplayName}: {role} endpoint node was not found; add both endpoints before RelateAsync.");
        return nodeId;
    }

    private static void ValidateNodeForWrite(GraphSnapshot draft, NodeTypeRuntime type, GraphValue key, Dictionary<int, GraphValue> properties, NodeId? exclude)
    {
        EntityMapping.ValidateRequiredAndTypes(type.Properties, properties, type.DisplayName);
        if (draft.TryGetNodeIdByKey(type.PrimaryLabelId, key, out var existing) && !(exclude is { } excluded && existing == excluded))
            throw new UniqueConstraintViolationException("BRAID-CONSTRAINT-011", $"{type.DisplayName}: duplicate external key for '{type.KeyProperty.Name}'.");

        foreach (var property in type.Properties.Properties)
        {
            if (!property.Unique || property.IsKey) continue;
            if (!properties.TryGetValue(property.Id, out var value)) continue;
            if (draft.HasNodeWithUniqueProperty(type.PrimaryLabelId, property.Id, value, exclude))
                throw new UniqueConstraintViolationException("BRAID-CONSTRAINT-012", $"{type.DisplayName}: unique property '{property.Name}' is already assigned to another node.");
        }

        for (var indexOrdinal = 0; indexOrdinal < type.Definition.Indexes.Count; indexOrdinal++)
        {
            var index = type.Definition.Indexes[indexOrdinal];
            if (!index.Unique) continue;
            var tuple = new GraphValue[index.PropertyNames.Count];
            var complete = true;
            for (var i = 0; i < index.PropertyNames.Count; i++)
            {
                var propertyId = type.Properties.ByName[index.PropertyNames[i]];
                if (!properties.TryGetValue(propertyId, out tuple[i])) { complete = false; break; }
            }

            if (complete && draft.HasNodeWithUniqueIndex(type.PrimaryLabelId, indexOrdinal, tuple, exclude))
                throw new UniqueConstraintViolationException("BRAID-CONSTRAINT-013", $"{type.DisplayName}: composite unique constraint '{index.Name}' is already satisfied by another node.");
        }
    }

    private static void ValidateRelationshipForWrite(GraphSnapshot draft, RelationshipTypeRuntime type, GraphValue? key, Dictionary<int, GraphValue> properties, RelationshipId? exclude)
    {
        EntityMapping.ValidateRequiredAndTypes(type.Properties, properties, type.DisplayName);
        if (type.KeyProperty is not null && key is { } keyValue)
        {
            if (draft.TryGetRelationshipIdByKey(type.TypeId, keyValue, out var existing) && !(exclude is { } excluded && existing == excluded))
                throw new UniqueConstraintViolationException("BRAID-CONSTRAINT-011", $"{type.DisplayName}: duplicate external key for '{type.KeyProperty.Name}'.");
        }

        foreach (var property in type.Properties.Properties)
        {
            if (!property.Unique || property.IsKey) continue;
            if (!properties.TryGetValue(property.Id, out var value)) continue;
            if (draft.HasRelationshipWithUniqueProperty(type.TypeId, property.Id, value, exclude))
                throw new UniqueConstraintViolationException("BRAID-CONSTRAINT-012", $"{type.DisplayName}: unique property '{property.Name}' is already assigned to another relationship.");
        }

        for (var indexOrdinal = 0; indexOrdinal < type.Definition.Indexes.Count; indexOrdinal++)
        {
            var index = type.Definition.Indexes[indexOrdinal];
            if (!index.Unique) continue;
            var tuple = new GraphValue[index.PropertyNames.Count];
            var complete = true;
            for (var i = 0; i < index.PropertyNames.Count; i++)
            {
                var propertyId = type.Properties.ByName[index.PropertyNames[i]];
                if (!properties.TryGetValue(propertyId, out tuple[i])) { complete = false; break; }
            }

            if (complete && draft.HasRelationshipWithUniqueIndex(type.TypeId, indexOrdinal, tuple, exclude))
                throw new UniqueConstraintViolationException("BRAID-CONSTRAINT-013", $"{type.DisplayName}: composite unique constraint '{index.Name}' is already satisfied by another relationship.");
        }
    }

    private int[] ResolveNodeLabels(NodeTypeRuntime type, string[] additionalLabels)
    {
        var ids = new HashSet<int>(type.StaticLabelIds);
        foreach (var label in additionalLabels)
        {
            if (string.IsNullOrWhiteSpace(label))
                throw new ConstraintViolationException("BRAID-CONSTRAINT-004", "Additional labels must not be empty or whitespace.");
            if (_runtime.IsClosed && !_runtime.IsDeclaredNodeLabel(label))
                throw new ConstraintViolationException("BRAID-CONSTRAINT-004", $"Label '{label}' is not declared in the closed schema model.");
            ids.Add(_runtime.GetOrAddLabelId(label));
        }

        return ids.ToArray();
    }

    private ValueTask<TNode?> GuardedGet<TNode>(object key, CancellationToken cancellationToken) where TNode : class
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureActive();
            var type = _runtime.GetNodeType(typeof(TNode));
            var keyValue = EntityMapping.KeyValueFromObject(type.KeyProperty, key);
            return new ValueTask<TNode?>(EntityMapping.HydrateByKey<TNode>(_draft, keyValue));
        }
        catch (OperationCanceledException)
        {
            Abort();
            throw;
        }
    }

    private ValueTask GuardedDeleteNode<TNode>(object key, DeleteMode mode, bool throwIfMissing, CancellationToken cancellationToken) where TNode : class
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureActive();
            var type = _runtime.GetNodeType(typeof(TNode));
            var keyValue = EntityMapping.KeyValueFromObject(type.KeyProperty, key);
            if (!_draft.TryGetNodeIdByKey(type.PrimaryLabelId, keyValue, out var nodeId) || !_draft.TryGetNode(nodeId, out _))
            {
                if (throwIfMissing) throw new ConstraintViolationException("BRAID-CONSTRAINT-006", $"{type.DisplayName}: node with the supplied key was not found.");
                return default;
            }

            if (mode == DeleteMode.Restrict)
            {
                if (_draft.GetIncident(nodeId).Length > 0)
                    throw new ConstraintViolationException("BRAID-CONSTRAINT-005", $"{type.DisplayName}: cannot delete node because it still has incident relationships; delete them first or use DeleteMode.Detach.");
            }
            else if (mode == DeleteMode.Detach)
            {
                foreach (var relationshipId in _draft.GetIncident(nodeId))
                {
                    if (_draft.RemoveRelationship(relationshipId))
                        _pendingRecords.Add(new WalDeleteRelationshipRecord(relationshipId));
                }
            }
            else
            {
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported delete mode.");
            }

            if (_draft.RemoveNode(nodeId))
                _pendingRecords.Add(new WalDeleteNodeRecord(nodeId));
            return default;
        }
        catch (OperationCanceledException)
        {
            Abort();
            throw;
        }
    }

    private ValueTask GuardedChangeLabel<TNode>(object key, string label, bool add, CancellationToken cancellationToken) where TNode : class
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureActive();
            ArgumentException.ThrowIfNullOrWhiteSpace(label);
            var type = _runtime.GetNodeType(typeof(TNode));
            var keyValue = EntityMapping.KeyValueFromObject(type.KeyProperty, key);
            if (!_draft.TryGetNodeIdByKey(type.PrimaryLabelId, keyValue, out var nodeId) || !_draft.TryGetNode(nodeId, out var node))
                throw new ConstraintViolationException("BRAID-CONSTRAINT-006", $"{type.DisplayName}: node with the supplied key was not found.");

            if (add)
            {
                if (_runtime.IsClosed && !_runtime.IsDeclaredNodeLabel(label))
                    throw new ConstraintViolationException("BRAID-CONSTRAINT-004", $"Label '{label}' is not declared in the closed schema model.");
                var labelId = _runtime.GetOrAddLabelId(label);
                if (node.HasLabel(labelId)) return default;
                var labelledNode = node.WithAddedLabel(labelId).WithVersion(_targetVersion);
                _draft.ReplaceNode(labelledNode);
                _pendingRecords.Add(new WalPutNodeRecord(labelledNode));
                return default;
            }

            if (!_runtime.TryGetLabelId(label, out var removeLabelId) || !node.HasLabel(removeLabelId)) return default;
            if (removeLabelId == node.PrimaryLabelId)
                throw new ConstraintViolationException("BRAID-CONSTRAINT-008", $"{type.DisplayName}: the model primary label '{label}' cannot be removed.");
            var unlabelledNode = node.WithRemovedLabel(removeLabelId).WithVersion(_targetVersion);
            _draft.ReplaceNode(unlabelledNode);
            _pendingRecords.Add(new WalPutNodeRecord(unlabelledNode));
            return default;
        }
        catch (OperationCanceledException)
        {
            Abort();
            throw;
        }
    }

    bool ITextSession.IsReadOnly => false;

    NodeId ITextSession.CreateTextNode(string[] labels, IReadOnlyDictionary<string, GraphValue> properties)
    {
        EnsureActive();
        ArgumentNullException.ThrowIfNull(labels);
        ArgumentNullException.ThrowIfNull(properties);
        NodeTypeRuntime? type = null;
        foreach (var label in labels)
        {
            if (string.IsNullOrWhiteSpace(label))
                throw new ConstraintViolationException("BRAID-CONSTRAINT-004", "Labels must not be empty or whitespace.");
            if (_runtime.TryGetLabelId(label, out var labelId))
                type ??= _runtime.FindNodeTypeByPrimaryLabel(labelId);
            else if (_runtime.IsClosed)
                throw new ConstraintViolationException("BRAID-CONSTRAINT-004", $"Label '{label}' is not declared in the closed schema model.");
        }

        if (_runtime.IsClosed && type is null)
            throw new ConstraintViolationException("BRAID-CONSTRAINT-004", "A node created in closed schema mode must declare a mapped node type label.");
        var labelIds = new HashSet<int>();
        if (type is not null)
        {
            foreach (var staticLabel in type.StaticLabelIds) labelIds.Add(staticLabel);
        }

        foreach (var label in labels) labelIds.Add(_runtime.GetOrAddLabelId(label));
        var mappedProperties = new Dictionary<int, GraphValue>();
        foreach (var (name, value) in properties)
            mappedProperties[ResolveTextPropertyId(type, name)] = value;
        if (type is not null)
        {
            var key = EntityMapping.RequireNodeKey(type, mappedProperties);
            ValidateNodeForWrite(_draft, type, key, mappedProperties, exclude: null);
        }

        var nodeId = _draft.AllocateNodeId();
        var record = new NodeRecord(nodeId, _targetVersion, labelIds, mappedProperties, type?.PrimaryLabelId ?? 0);
        _draft.AddNode(record);
        _pendingRecords.Add(new WalPutNodeRecord(record));
        return nodeId;
    }

    RelationshipId ITextSession.CreateTextRelationship(string typeName, NodeId source, NodeId target, IReadOnlyDictionary<string, GraphValue> properties)
    {
        EnsureActive();
        ArgumentException.ThrowIfNullOrWhiteSpace(typeName);
        ArgumentNullException.ThrowIfNull(properties);
        var type = FindTextRelationshipType(typeName);
        if (type is null && _runtime.IsClosed)
            throw new ConstraintViolationException("BRAID-CONSTRAINT-004", $"Relationship type '{typeName}' is not declared in the closed schema model.");
        if (!_draft.TryGetNode(source, out _) || !_draft.TryGetNode(target, out _))
            throw new ConstraintViolationException("BRAID-CONSTRAINT-007", "Relationship endpoints must be existing nodes.");
        var mappedProperties = new Dictionary<int, GraphValue>();
        foreach (var (name, value) in properties)
            mappedProperties[ResolveTextPropertyId(type, name)] = value;
        GraphValue? key = null;
        if (type is not null)
        {
            if (type.KeyProperty is not null) key = EntityMapping.RequireRelationshipKey(type, mappedProperties);
            ValidateRelationshipForWrite(_draft, type, key, mappedProperties, exclude: null);
        }

        var typeId = type?.TypeId ?? _runtime.GetOrAddRelationshipTypeId(typeName);
        var relationshipId = _draft.AllocateRelationshipId();
        var record = new RelationshipRecord(relationshipId, _targetVersion, typeId, source, target, mappedProperties);
        _draft.AddRelationship(record);
        _pendingRecords.Add(new WalPutRelationshipRecord(record));
        return relationshipId;
    }

    void ITextSession.SetTextNodeProperty(NodeId nodeId, string property, GraphValue value)
    {
        EnsureActive();
        if (!_draft.TryGetNode(nodeId, out var node))
            throw new ConstraintViolationException("BRAID-CONSTRAINT-006", "Node was not found.");
        var type = _runtime.FindNodeTypeByPrimaryLabel(node.PrimaryLabelId);
        var propertyId = ResolveTextPropertyId(type, property);
        var merged = new Dictionary<int, GraphValue>(node.Properties) { [propertyId] = value };
        if (type is not null)
        {
            if (propertyId == type.KeyProperty.Id && node.TryGetProperty(propertyId, out var oldKey) && !oldKey.Equals(value))
                throw new KeyMutationException("BRAID-CONSTRAINT-022", $"{type.DisplayName}: external key property '{type.KeyProperty.Name}' cannot be changed.");
            var key = EntityMapping.RequireNodeKey(type, merged);
            ValidateNodeForWrite(_draft, type, key, merged, node.Id);
        }

        var updated = new NodeRecord(node.Id, _targetVersion, node.LabelIds, merged, node.PrimaryLabelId);
        _draft.ReplaceNode(updated);
        _pendingRecords.Add(new WalPutNodeRecord(updated));
    }

    void ITextSession.RemoveTextNodeProperty(NodeId nodeId, string property)
    {
        EnsureActive();
        if (!_draft.TryGetNode(nodeId, out var node))
            throw new ConstraintViolationException("BRAID-CONSTRAINT-006", "Node was not found.");
        if (!_runtime.TryGetPropertyId(property, out var propertyId) || !node.TryGetProperty(propertyId, out _)) return;
        var type = _runtime.FindNodeTypeByPrimaryLabel(node.PrimaryLabelId);
        if (type is not null && propertyId == type.KeyProperty.Id)
            throw new KeyMutationException("BRAID-CONSTRAINT-008", $"{type.DisplayName}: external key property '{type.KeyProperty.Name}' cannot be removed.");
        var merged = new Dictionary<int, GraphValue>(node.Properties);
        merged.Remove(propertyId);
        if (type is not null)
        {
            var key = EntityMapping.RequireNodeKey(type, merged);
            ValidateNodeForWrite(_draft, type, key, merged, node.Id);
        }

        var updated = new NodeRecord(node.Id, _targetVersion, node.LabelIds, merged, node.PrimaryLabelId);
        _draft.ReplaceNode(updated);
        _pendingRecords.Add(new WalPutNodeRecord(updated));
    }

    void ITextSession.SetTextRelationshipProperty(RelationshipId relationshipId, string property, GraphValue value)
    {
        EnsureActive();
        if (!_draft.TryGetRelationship(relationshipId, out var relationship))
            throw new ConstraintViolationException("BRAID-CONSTRAINT-006", "Relationship was not found.");
        var type = _runtime.FindRelationshipTypeByTypeId(relationship.TypeId);
        var propertyId = ResolveTextPropertyId(type, property);
        var merged = new Dictionary<int, GraphValue>(relationship.Properties) { [propertyId] = value };
        GraphValue? key = null;
        if (type is not null)
        {
            if (type.KeyProperty is not null)
            {
                if (propertyId == type.KeyProperty.Id && relationship.TryGetProperty(propertyId, out var oldKey) && !oldKey.Equals(value))
                    throw new KeyMutationException("BRAID-CONSTRAINT-022", $"{type.DisplayName}: external key property '{type.KeyProperty.Name}' cannot be changed.");
                key = EntityMapping.RequireRelationshipKey(type, merged);
            }

            ValidateRelationshipForWrite(_draft, type, key, merged, relationship.Id);
        }

        var updated = new RelationshipRecord(relationship.Id, _targetVersion, relationship.TypeId, relationship.Source, relationship.Target, merged);
        _draft.ReplaceRelationship(updated);
        _pendingRecords.Add(new WalPutRelationshipRecord(updated));
    }

    void ITextSession.RemoveTextRelationshipProperty(RelationshipId relationshipId, string property)
    {
        EnsureActive();
        if (!_draft.TryGetRelationship(relationshipId, out var relationship))
            throw new ConstraintViolationException("BRAID-CONSTRAINT-006", "Relationship was not found.");
        if (!_runtime.TryGetPropertyId(property, out var propertyId) || !relationship.TryGetProperty(propertyId, out _)) return;
        var type = _runtime.FindRelationshipTypeByTypeId(relationship.TypeId);
        if (type is not null && type.KeyProperty is not null && propertyId == type.KeyProperty.Id)
            throw new KeyMutationException("BRAID-CONSTRAINT-008", $"{type.DisplayName}: external key property '{type.KeyProperty.Name}' cannot be removed.");
        var merged = new Dictionary<int, GraphValue>(relationship.Properties);
        merged.Remove(propertyId);
        GraphValue? key = null;
        if (type is not null)
        {
            if (type.KeyProperty is not null) key = EntityMapping.RequireRelationshipKey(type, merged);
            ValidateRelationshipForWrite(_draft, type, key, merged, relationship.Id);
        }

        var updated = new RelationshipRecord(relationship.Id, _targetVersion, relationship.TypeId, relationship.Source, relationship.Target, merged);
        _draft.ReplaceRelationship(updated);
        _pendingRecords.Add(new WalPutRelationshipRecord(updated));
    }

    void ITextSession.AddTextLabel(NodeId nodeId, string label)
    {
        EnsureActive();
        if (!_draft.TryGetNode(nodeId, out var node))
            throw new ConstraintViolationException("BRAID-CONSTRAINT-006", "Node was not found.");
        if (string.IsNullOrWhiteSpace(label))
            throw new ConstraintViolationException("BRAID-CONSTRAINT-004", "Labels must not be empty or whitespace.");
        if (_runtime.IsClosed && !_runtime.IsDeclaredNodeLabel(label))
            throw new ConstraintViolationException("BRAID-CONSTRAINT-004", $"Label '{label}' is not declared in the closed schema model.");
        var labelId = _runtime.GetOrAddLabelId(label);
        if (node.HasLabel(labelId)) return;
        var updated = node.WithAddedLabel(labelId).WithVersion(_targetVersion);
        _draft.ReplaceNode(updated);
        _pendingRecords.Add(new WalPutNodeRecord(updated));
    }

    void ITextSession.RemoveTextLabel(NodeId nodeId, string label)
    {
        EnsureActive();
        if (!_draft.TryGetNode(nodeId, out var node))
            throw new ConstraintViolationException("BRAID-CONSTRAINT-006", "Node was not found.");
        if (!_runtime.TryGetLabelId(label, out var labelId) || !node.HasLabel(labelId)) return;
        if (labelId == node.PrimaryLabelId && _runtime.FindNodeTypeByPrimaryLabel(node.PrimaryLabelId) is not null)
            throw new ConstraintViolationException("BRAID-CONSTRAINT-008", $"Label '{label}' is the model primary label and cannot be removed.");
        var updated = node.WithRemovedLabel(labelId).WithVersion(_targetVersion);
        _draft.ReplaceNode(updated);
        _pendingRecords.Add(new WalPutNodeRecord(updated));
    }

    void ITextSession.DeleteTextRelationship(RelationshipId relationshipId)
    {
        EnsureActive();
        if (!_draft.TryGetRelationship(relationshipId, out _)) return;
        _draft.RemoveRelationship(relationshipId);
        _pendingRecords.Add(new WalDeleteRelationshipRecord(relationshipId));
    }

    void ITextSession.DeleteTextNode(NodeId nodeId, bool detach)
    {
        EnsureActive();
        if (!_draft.TryGetNode(nodeId, out _)) return;
        var incident = _draft.GetIncident(nodeId);
        if (incident.Length > 0 && !detach)
            throw new ConstraintViolationException("BRAID-CONSTRAINT-005", "Cannot delete node because it still has incident relationships; use DETACH DELETE or delete the relationships first.");
        foreach (var relationshipId in incident)
        {
            if (_draft.RemoveRelationship(relationshipId))
                _pendingRecords.Add(new WalDeleteRelationshipRecord(relationshipId));
        }

        if (_draft.RemoveNode(nodeId))
            _pendingRecords.Add(new WalDeleteNodeRecord(nodeId));
    }

    private int ResolveTextPropertyId(NodeTypeRuntime? type, string property)
    {
        if (string.IsNullOrWhiteSpace(property)) throw new ConstraintViolationException("BRAID-CONSTRAINT-004", "Property name must not be empty or whitespace.");
        if (type is not null && type.Properties.ByName.TryGetValue(property, out var id)) return id;
        if (type is not null && _runtime.IsClosed)
            throw new ConstraintViolationException("BRAID-CONSTRAINT-004", $"{type.DisplayName}: property '{property}' is not declared in the closed schema model.");
        return _runtime.GetOrAddPropertyKeyId(property);
    }

    private int ResolveTextPropertyId(RelationshipTypeRuntime? type, string property)
    {
        if (string.IsNullOrWhiteSpace(property)) throw new ConstraintViolationException("BRAID-CONSTRAINT-004", "Property name must not be empty or whitespace.");
        if (type is not null && type.Properties.ByName.TryGetValue(property, out var id)) return id;
        if (type is not null && _runtime.IsClosed)
            throw new ConstraintViolationException("BRAID-CONSTRAINT-004", $"{type.DisplayName}: property '{property}' is not declared in the closed schema model.");
        return _runtime.GetOrAddPropertyKeyId(property);
    }

    private RelationshipTypeRuntime? FindTextRelationshipType(string typeName)
        => _runtime.RelationshipsByTypeId.Values.FirstOrDefault(type => string.Equals(type.Type, typeName, StringComparison.Ordinal));

    private void EnsureActive()
    {
        if (_completed) throw new InvalidOperationException("The write session has already completed and cannot be reused.");
    }

    private void Abort()
    {
        if (_completed) return;
        _completed = true;
        _database.ReleaseWriter();
    }

    GraphSnapshot IQuerySource.GetQuerySnapshot()
    {
        EnsureActive();
        return _draft;
    }

    ModelRuntime IQuerySource.Runtime => _runtime;

    int IQuerySource.MaxExpansionDepth => _database.Options.MaxExpansionDepth;

    string IQuerySource.ModelFingerprint => _runtime.Model?.Fingerprint ?? "none";
}
