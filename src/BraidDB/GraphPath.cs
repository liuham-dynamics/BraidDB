using System.Collections.ObjectModel;

namespace BraidDB;

/// <summary>Read-only alternating node/relationship path result (Length in hops, Nodes length = Edges length + 1).</summary>
/// <typeparam name="TNode">Node POCO type of the path.</typeparam>
/// <typeparam name="TEdge">Relationship POCO type of the path.</typeparam>
public sealed class GraphPath<TNode, TEdge>
{
    private readonly ReadOnlyCollection<TNode> _nodes;
    private readonly ReadOnlyCollection<TEdge> _edges;

    internal GraphPath(IReadOnlyList<TNode> nodes, IReadOnlyList<TEdge> edges)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(edges);
        if (nodes.Count != edges.Count + 1 || nodes.Count == 0)
            throw new ArgumentException("A graph path requires alternating nodes and edges (Nodes.Count == Edges.Count + 1).");
        _nodes = new ReadOnlyCollection<TNode>(nodes.ToArray());
        _edges = new ReadOnlyCollection<TEdge>(edges.ToArray());
    }

    /// <summary>Gets the number of hops (relationships) in the path.</summary>
    public int Length => _edges.Count;

    /// <summary>Gets the read-only nodes from start to end.</summary>
    public IReadOnlyList<TNode> Nodes => _nodes;

    /// <summary>Gets the read-only relationships traversed in order.</summary>
    public IReadOnlyList<TEdge> Edges => _edges;

    /// <summary>Gets the start node.</summary>
    public TNode Start => _nodes[0];

    /// <summary>Gets the end node.</summary>
    public TNode End => _nodes[^1];
}

/// <summary>
/// Result row of an optional hop: preserves the left row with <see cref="HasMatch"/> false, or one row per matching
/// relationship with hydrated <see cref="Target"/> and <see cref="Edge"/>.
/// </summary>
/// <typeparam name="TLeft">Node type on the left side.</typeparam>
/// <typeparam name="TEdge">Relationship POCO type.</typeparam>
/// <typeparam name="TTarget">Optional target node POCO type.</typeparam>
public sealed class GraphOptional<TLeft, TEdge, TTarget>
{
    internal GraphOptional(TLeft source, TTarget? target, TEdge? edge)
    {
        Source = source;
        Target = target;
        Edge = edge;
    }

    /// <summary>Gets the preserved left/source node.</summary>
    public TLeft Source { get; }

    /// <summary>Gets the preserved left/source node (alias of <see cref="Source"/>).</summary>
    public TLeft Left => Source;

    /// <summary>Gets the hydrated target node, or null when no relationship matched.</summary>
    public TTarget? Target { get; }

    /// <summary>Gets the hydrated relationship, or null when no relationship matched.</summary>
    public TEdge? Edge { get; }

    /// <summary>Gets a value indicating whether a matching hop existed.</summary>
    public bool HasMatch => Target is not null;
}

/// <summary>Result of <c>ShortestPathAsync</c>: exposes the deterministic path and/or all shortest paths.</summary>
/// <typeparam name="TNode">Node POCO type.</typeparam>
/// <typeparam name="TEdge">Relationship POCO type.</typeparam>
public sealed class ShortestPathResult<TNode, TEdge> : IReadOnlyList<GraphPath<TNode, TEdge>>
{
    private readonly ReadOnlyCollection<GraphPath<TNode, TEdge>> _paths;

    internal ShortestPathResult(IReadOnlyList<GraphPath<TNode, TEdge>> paths)
    {
        _paths = new ReadOnlyCollection<GraphPath<TNode, TEdge>>(paths.ToArray());
    }

    /// <summary>Gets a value indicating whether at least one shortest path exists.</summary>
    public bool HasPath => _paths.Count > 0;

    /// <summary>Gets the deterministically selected path (first path for <see cref="ShortestPathKind.All"/>), or null.</summary>
    public GraphPath<TNode, TEdge>? Path => _paths.Count > 0 ? _paths[0] : null;

    /// <summary>Gets all selected shortest paths (one for <see cref="ShortestPathKind.Any"/>, every shortest path up to the cap for All).</summary>
    public IReadOnlyList<GraphPath<TNode, TEdge>> Paths => _paths;

    /// <summary>Gets the number of selected shortest paths.</summary>
    public int Count => _paths.Count;

    /// <summary>Gets the selected path at <paramref name="index"/>.</summary>
    /// <param name="index">Zero-based path index.</param>
    public GraphPath<TNode, TEdge> this[int index] => _paths[index];

    /// <summary>Enumerates selected shortest paths.</summary>
    public IEnumerator<GraphPath<TNode, TEdge>> GetEnumerator() => _paths.GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>Implicitly selects <see cref="Path"/> for single-path assignment.</summary>
    /// <param name="result">Shortest-path result.</param>
    public static implicit operator GraphPath<TNode, TEdge>?(ShortestPathResult<TNode, TEdge> result)
        => result?.Path;
}
