namespace BraidDB;

/// <summary>Controls how node deletion treats incident relationships.</summary>
public enum DeleteMode
{
    /// <summary>Fail with <see cref="ConstraintViolationException"/> when incident relationships exist (default).</summary>
    Restrict = 0,

    /// <summary>Atomically delete all incident relationships and then the node.</summary>
    Detach = 1
}

/// <summary>Path uniqueness mode for variable-length traversal.</summary>
public enum PathMode
{
    /// <summary>Relationships cannot repeat within a path (default; GQL-aligned edge-unique deviation).</summary>
    Trail = 0,

    /// <summary>Relationships may repeat within the bounded path length.</summary>
    Walk = 1
}

/// <summary>Shortest-path result selection policy (unweighted hop count).</summary>
public enum ShortestPathKind
{
    /// <summary>Return one deterministic shortest path (tie-broken by internal IDs/insertion order).</summary>
    Any = 0,

    /// <summary>Return all shortest paths up to the configured result cap.</summary>
    All = 1
}

/// <summary>Opaque handle to an existing node. The internal dense identifier is not part of the public contract.</summary>
public readonly struct NodeHandle : IEquatable<NodeHandle>
{
    private readonly ulong _value;

    internal NodeHandle(Internal.NodeId id)
    {
        _value = id.Value;
    }

    /// <summary>Gets a value indicating whether this handle is empty (default).</summary>
    public bool IsNone => _value == 0;

    internal Internal.NodeId Id => new(_value);

    /// <inheritdoc />
    public bool Equals(NodeHandle other) => _value == other._value;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is NodeHandle other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => _value.GetHashCode();

    /// <summary>Equality operator.</summary>
    /// <param name="left">Left handle.</param>
    /// <param name="right">Right handle.</param>
    public static bool operator ==(NodeHandle left, NodeHandle right) => left.Equals(right);

    /// <summary>Inequality operator.</summary>
    /// <param name="left">Left handle.</param>
    /// <param name="right">Right handle.</param>
    public static bool operator !=(NodeHandle left, NodeHandle right) => !left.Equals(right);

    /// <inheritdoc />
    public override string ToString() => IsNone ? "NodeHandle(none)" : "NodeHandle(opaque)";
}

/// <summary>Opaque handle to an existing relationship of type <typeparamref name="TEdge"/>.</summary>
/// <typeparam name="TEdge">Relationship POCO type.</typeparam>
public readonly struct RelationshipHandle<TEdge> : IEquatable<RelationshipHandle<TEdge>>
    where TEdge : class
{
    private readonly ulong _value;

    internal RelationshipHandle(Internal.RelationshipId id)
    {
        _value = id.Value;
    }

    /// <summary>Gets a value indicating whether this handle is empty (default).</summary>
    public bool IsNone => _value == 0;

    internal Internal.RelationshipId Id => new(_value);

    /// <inheritdoc />
    public bool Equals(RelationshipHandle<TEdge> other) => _value == other._value;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is RelationshipHandle<TEdge> other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => _value.GetHashCode();

    /// <summary>Equality operator.</summary>
    /// <param name="left">Left handle.</param>
    /// <param name="right">Right handle.</param>
    public static bool operator ==(RelationshipHandle<TEdge> left, RelationshipHandle<TEdge> right) => left.Equals(right);

    /// <summary>Inequality operator.</summary>
    /// <param name="left">Left handle.</param>
    /// <param name="right">Right handle.</param>
    public static bool operator !=(RelationshipHandle<TEdge> left, RelationshipHandle<TEdge> right) => !left.Equals(right);

    /// <inheritdoc />
    public override string ToString() => IsNone ? "RelationshipHandle(none)" : "RelationshipHandle(opaque)";
}
