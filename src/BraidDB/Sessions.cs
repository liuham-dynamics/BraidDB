namespace BraidDB;

#pragma warning disable RS0026 // Pre-v1.0 unshipped API: key-type overloads mirror the four supported external key CLR types.

/// <summary>Read-only snapshot session. Not thread-safe; dispose when finished. Reads stay isolated from later commits.</summary>
public interface IReadSession : IAsyncDisposable
{
    /// <summary>Gets the visible database version captured by this read snapshot.</summary>
    long VisibleVersion { get; }

    /// <summary>Looks up a node by its <see cref="Guid"/> key and hydrates it, or returns null when absent.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    /// <param name="key">External key value.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask<TNode?> GetAsync<TNode>(Guid key, CancellationToken cancellationToken = default) where TNode : class;

    /// <summary>Looks up a node by its <see cref="string"/> key and hydrates it, or returns null when absent.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    /// <param name="key">External key value.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask<TNode?> GetAsync<TNode>(string key, CancellationToken cancellationToken = default) where TNode : class;

    /// <summary>Looks up a node by its <see cref="int"/> key and hydrates it, or returns null when absent.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    /// <param name="key">External key value.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask<TNode?> GetAsync<TNode>(int key, CancellationToken cancellationToken = default) where TNode : class;

    /// <summary>Looks up a node by its <see cref="long"/> key and hydrates it, or returns null when absent.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    /// <param name="key">External key value.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask<TNode?> GetAsync<TNode>(long key, CancellationToken cancellationToken = default) where TNode : class;

    /// <summary>Starts a typed fluent query over this session's snapshot view.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    GraphQuery<TNode, object> From<TNode>() where TNode : class;
}

/// <summary>
/// Read-write transaction session. One writer is active per database at a time; uncommitted changes are visible
/// only through this session until <see cref="CommitAsync"/> publishes them atomically. Dispose without commit rolls back.
/// </summary>
public interface IWriteSession : IReadSession
{
    /// <summary>Adds a node with its model static labels plus optional additional labels.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    /// <param name="entity">Node POCO with a valid external key.</param>
    /// <param name="additionalLabels">Optional additional labels.</param>
    ValueTask<NodeHandle> AddAsync<TNode>(TNode entity, params string[] additionalLabels) where TNode : class;

    /// <summary>Adds a node with cancellation and optional additional labels.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    /// <param name="entity">Node POCO with a valid external key.</param>
    /// <param name="cancellationToken">Cancellation token; cancellation rolls back the transaction.</param>
    /// <param name="additionalLabels">Optional additional labels.</param>
    ValueTask<NodeHandle> AddAsync<TNode>(TNode entity, CancellationToken cancellationToken, params string[] additionalLabels) where TNode : class;

    /// <summary>Adds a batch of nodes atomically: either all valid entities are staged or none from the batch is.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    /// <param name="entities">Entities in deterministic enumeration order.</param>
    /// <param name="additionalLabels">Optional additional labels applied to every entity in the batch.</param>
    ValueTask<IReadOnlyList<NodeHandle>> AddRangeAsync<TNode>(IEnumerable<TNode> entities, params string[] additionalLabels) where TNode : class;

    /// <summary>Adds a batch of nodes atomically with cancellation.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    /// <param name="entities">Entities in deterministic enumeration order.</param>
    /// <param name="cancellationToken">Cancellation token; cancellation rolls back the transaction.</param>
    /// <param name="additionalLabels">Optional additional labels applied to every entity in the batch.</param>
    ValueTask<IReadOnlyList<NodeHandle>> AddRangeAsync<TNode>(IEnumerable<TNode> entities, CancellationToken cancellationToken, params string[] additionalLabels) where TNode : class;

    /// <summary>Creates a directed relationship between two existing nodes; parallel edges and self-loops are allowed.</summary>
    /// <typeparam name="TFrom">Source node POCO type.</typeparam>
    /// <typeparam name="TEdge">Relationship POCO type implementing <see cref="IRelationship{TFrom, TTo}"/>.</typeparam>
    /// <typeparam name="TTo">Target node POCO type.</typeparam>
    /// <param name="source">Source node POCO (addressed by key).</param>
    /// <param name="target">Target node POCO (addressed by key).</param>
    /// <param name="edge">Relationship POCO with mapped properties.</param>
    /// <param name="cancellationToken">Cancellation token; cancellation rolls back the transaction.</param>
    ValueTask<RelationshipHandle<TEdge>> RelateAsync<TFrom, TEdge, TTo>(TFrom source, TTo target, TEdge edge, CancellationToken cancellationToken = default)
        where TFrom : class
        where TEdge : class, IRelationship<TFrom, TTo>
        where TTo : class;

    /// <summary>Replaces all declared mapped properties of the node located by the entity key; undeclared Open-schema properties are preserved.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    /// <param name="entity">Node POCO carrying the external key and replacement values.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask UpdateAsync<TNode>(TNode entity, CancellationToken cancellationToken = default) where TNode : class;

    /// <summary>Replaces declared mapped properties of the node identified by <paramref name="handle"/> and rejects key changes with <see cref="KeyMutationException"/>.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    /// <param name="handle">Opaque node handle returned by Add/AddRange.</param>
    /// <param name="entity">Node POCO with replacement values.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask UpdateAsync<TNode>(NodeHandle handle, TNode entity, CancellationToken cancellationToken = default) where TNode : class;

    /// <summary>Replaces declared mapped properties of an existing relationship; endpoints and external key cannot change.</summary>
    /// <typeparam name="TEdge">Relationship POCO type.</typeparam>
    /// <param name="handle">Relationship handle returned by RelateAsync.</param>
    /// <param name="edge">Relationship POCO with replacement values.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask UpdateAsync<TEdge>(RelationshipHandle<TEdge> handle, TEdge edge, CancellationToken cancellationToken = default) where TEdge : class;

    /// <summary>Deletes a node by Guid key; Restrict fails when incident relationships exist, Detach deletes them atomically.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    /// <param name="key">External key.</param>
    /// <param name="mode">Restrict (default) or Detach.</param>
    /// <param name="throwIfMissing">Throw instead of idempotent no-op when absent.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask DeleteAsync<TNode>(Guid key, DeleteMode mode = DeleteMode.Restrict, bool throwIfMissing = false, CancellationToken cancellationToken = default) where TNode : class;

    /// <summary>Deletes a node by string key; Restrict fails when incident relationships exist, Detach deletes them atomically.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    /// <param name="key">External key.</param>
    /// <param name="mode">Restrict (default) or Detach.</param>
    /// <param name="throwIfMissing">Throw instead of idempotent no-op when absent.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask DeleteAsync<TNode>(string key, DeleteMode mode = DeleteMode.Restrict, bool throwIfMissing = false, CancellationToken cancellationToken = default) where TNode : class;

    /// <summary>Deletes a node by int key; Restrict fails when incident relationships exist, Detach deletes them atomically.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    /// <param name="key">External key.</param>
    /// <param name="mode">Restrict (default) or Detach.</param>
    /// <param name="throwIfMissing">Throw instead of idempotent no-op when absent.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask DeleteAsync<TNode>(int key, DeleteMode mode = DeleteMode.Restrict, bool throwIfMissing = false, CancellationToken cancellationToken = default) where TNode : class;

    /// <summary>Deletes a node by long key; Restrict fails when incident relationships exist, Detach deletes them atomically.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    /// <param name="key">External key.</param>
    /// <param name="mode">Restrict (default) or Detach.</param>
    /// <param name="throwIfMissing">Throw instead of idempotent no-op when absent.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask DeleteAsync<TNode>(long key, DeleteMode mode = DeleteMode.Restrict, bool throwIfMissing = false, CancellationToken cancellationToken = default) where TNode : class;

    /// <summary>Deletes an existing relationship by handle; missing handles are idempotent no-ops unless requested.</summary>
    /// <typeparam name="TEdge">Relationship POCO type.</typeparam>
    /// <param name="handle">Relationship handle.</param>
    /// <param name="throwIfMissing">Throw instead of idempotent no-op when absent.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask DeleteAsync<TEdge>(RelationshipHandle<TEdge> handle, bool throwIfMissing = false, CancellationToken cancellationToken = default) where TEdge : class;

    /// <summary>Deletes a relationship by its optional external key; idempotent no-op when absent unless requested.</summary>
    /// <typeparam name="TEdge">Relationship POCO type.</typeparam>
    /// <typeparam name="TKey">External key CLR type.</typeparam>
    /// <param name="key">External relationship key.</param>
    /// <param name="throwIfMissing">Throw instead of idempotent no-op when absent.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask DeleteAsync<TEdge, TKey>(TKey key, bool throwIfMissing = false, CancellationToken cancellationToken = default)
        where TEdge : class;

    /// <summary>Adds a label to a node by Guid key.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    /// <param name="key">Node external key.</param>
    /// <param name="label">Label to add (must be declared in Closed schema mode).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask AddLabelAsync<TNode>(Guid key, string label, CancellationToken cancellationToken = default) where TNode : class;

    /// <summary>Adds a label to a node by string key.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    /// <param name="key">Node external key.</param>
    /// <param name="label">Label to add.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask AddLabelAsync<TNode>(string key, string label, CancellationToken cancellationToken = default) where TNode : class;

    /// <summary>Adds a label to a node by int key.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    /// <param name="key">Node external key.</param>
    /// <param name="label">Label to add.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask AddLabelAsync<TNode>(int key, string label, CancellationToken cancellationToken = default) where TNode : class;

    /// <summary>Adds a label to a node by long key.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    /// <param name="key">Node external key.</param>
    /// <param name="label">Label to add.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask AddLabelAsync<TNode>(long key, string label, CancellationToken cancellationToken = default) where TNode : class;

    /// <summary>Removes a non-primary label from a node by Guid key.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    /// <param name="key">Node external key.</param>
    /// <param name="label">Label to remove; the model primary label cannot be removed.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask RemoveLabelAsync<TNode>(Guid key, string label, CancellationToken cancellationToken = default) where TNode : class;

    /// <summary>Removes a non-primary label from a node by string key.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    /// <param name="key">Node external key.</param>
    /// <param name="label">Label to remove.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask RemoveLabelAsync<TNode>(string key, string label, CancellationToken cancellationToken = default) where TNode : class;

    /// <summary>Removes a non-primary label from a node by int key.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    /// <param name="key">Node external key.</param>
    /// <param name="label">Label to remove.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask RemoveLabelAsync<TNode>(int key, string label, CancellationToken cancellationToken = default) where TNode : class;

    /// <summary>Removes a non-primary label from a node by long key.</summary>
    /// <typeparam name="TNode">Mapped node POCO type.</typeparam>
    /// <param name="key">Node external key.</param>
    /// <param name="label">Label to remove.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask RemoveLabelAsync<TNode>(long key, string label, CancellationToken cancellationToken = default) where TNode : class;

    /// <summary>Atomically publishes the transaction; after commit the session cannot be reused.</summary>
    /// <param name="cancellationToken">Cancellation token; cancellation rolls back the transaction.</param>
    ValueTask CommitAsync(CancellationToken cancellationToken = default);

    /// <summary>Discards staged changes and releases the writer ticket; idempotent.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask RollbackAsync(CancellationToken cancellationToken = default);
}

#pragma warning restore RS0026
