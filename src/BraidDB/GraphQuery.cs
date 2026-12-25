using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using BraidDB.Internal;
using BraidDB.Internal.Query;

namespace BraidDB;

#pragma warning disable RS0026 // API overloads intentionally include one-hop and bounded Out/AnyAsync terminals.

/// <summary>
/// Immutable, composable typed fluent query over a BraidDB model. No work executes until an async terminal is
/// invoked. <typeparamref name="TNode"/> is the current result node type (or projection/optional result) and
/// <typeparamref name="TEdge"/> is the most recent traversal relationship type (or <see cref="object"/>).
/// </summary>
/// <typeparam name="TNode">Current row node/projection/optional result type.</typeparam>
/// <typeparam name="TEdge">Most recent relationship POCO type, or <see cref="object"/> before traversal/projection.</typeparam>
public sealed class GraphQuery<TNode, TEdge>
{
    private readonly IQuerySource _source;
    private readonly QueryDefinition _definition;

    internal GraphQuery(IQuerySource source, QueryDefinition definition)
    {
        _source = source;
        _definition = definition;
    }

    internal static GraphQuery<TStart, object> Start<TStart>(IQuerySource source)
        where TStart : class
    {
        var type = source.Runtime.GetNodeType(typeof(TStart));
        return new GraphQuery<TStart, object>(source, new QueryDefinition(type, [], null));
    }

    /// <summary>Filters rows by a translated Boolean predicate; multiple Where calls are ANDed.</summary>
    /// <param name="predicate">Predicate over mapped POCO properties.</param>
    /// <exception cref="QueryTranslationException">The expression contains an unsupported form or cannot follow Select/Optional.</exception>
    public GraphQuery<TNode, TEdge> Where(Expression<Func<TNode, bool>> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var type = RequireNodeChain("Where");
        var binding = new ParameterBinding(type);
        var translated = QueryExpressionTranslator.TranslatePredicate(predicate, binding, "Where");
        return new GraphQuery<TNode, TEdge>(_source, _definition.With(new FilterStage(translated)));
    }

    /// <summary>Traverses one outgoing relationship hop using adjacency indexes.</summary>
    /// <typeparam name="TEdgeIn">Relationship POCO type.</typeparam>
    /// <typeparam name="TTo">Target node POCO type.</typeparam>
    /// <param name="edgeFilter">Optional edge predicate.</param>
    public GraphQuery<TTo, TEdgeIn> Out<TEdgeIn, TTo>(Expression<Func<TEdgeIn, bool>>? edgeFilter = null)
        where TEdgeIn : class
        where TTo : class
        => new(_source, _definition.With(BuildExpandStage<TEdgeIn>(ExpandDirection.Out, 1, 1, PathMode.Trail, edgeFilter, optional: false, typeof(TTo))));

    /// <summary>Traverses outgoing relationships for a bounded variable-length range, emitting every hop length in [minHops, maxHops].</summary>
    /// <typeparam name="TEdgeIn">Relationship POCO type.</typeparam>
    /// <typeparam name="TTo">Target node POCO type.</typeparam>
    /// <param name="minHops">Minimum hop count (at least 1).</param>
    /// <param name="maxHops">Maximum hop count (finite and no greater than configured MaxExpansionDepth).</param>
    /// <param name="mode">Trail (default, edge-unique) or Walk.</param>
    /// <param name="edgeFilter">Optional edge predicate applied during expansion.</param>
    public GraphQuery<TTo, TEdgeIn> Out<TEdgeIn, TTo>(int minHops, int maxHops, PathMode mode = PathMode.Trail, Expression<Func<TEdgeIn, bool>>? edgeFilter = null)
        where TEdgeIn : class
        where TTo : class
        => new(_source, _definition.With(BuildExpandStage<TEdgeIn>(ExpandDirection.Out, minHops, maxHops, mode, edgeFilter, optional: false, typeof(TTo))));

    /// <summary>Traverses one incoming relationship hop using adjacency indexes.</summary>
    /// <typeparam name="TEdgeIn">Relationship POCO type.</typeparam>
    /// <typeparam name="TFrom">Source node POCO type.</typeparam>
    /// <param name="edgeFilter">Optional edge predicate.</param>
    public GraphQuery<TFrom, TEdgeIn> In<TEdgeIn, TFrom>(Expression<Func<TEdgeIn, bool>>? edgeFilter = null)
        where TEdgeIn : class
        where TFrom : class
        => new(_source, _definition.With(BuildExpandStage<TEdgeIn>(ExpandDirection.In, 1, 1, PathMode.Trail, edgeFilter, optional: false, typeof(TFrom))));

    /// <summary>Traverses incoming relationships for a bounded variable-length range.</summary>
    /// <typeparam name="TEdgeIn">Relationship POCO type.</typeparam>
    /// <typeparam name="TFrom">Source node POCO type.</typeparam>
    /// <param name="minHops">Minimum hop count (at least 1).</param>
    /// <param name="maxHops">Maximum hop count.</param>
    /// <param name="mode">Trail (default) or Walk.</param>
    /// <param name="edgeFilter">Optional edge predicate.</param>
    public GraphQuery<TFrom, TEdgeIn> In<TEdgeIn, TFrom>(int minHops, int maxHops, PathMode mode = PathMode.Trail, Expression<Func<TEdgeIn, bool>>? edgeFilter = null)
        where TEdgeIn : class
        where TFrom : class
        => new(_source, _definition.With(BuildExpandStage<TEdgeIn>(ExpandDirection.In, minHops, maxHops, mode, edgeFilter, optional: false, typeof(TFrom))));

    /// <summary>Traverses one relationship hop in either direction of the relationship type, emitting the opposite endpoint per relationship.</summary>
    /// <typeparam name="TEdgeIn">Relationship POCO type.</typeparam>
    /// <typeparam name="TNeighbor">Opposite node POCO type.</typeparam>
    /// <param name="edgeFilter">Optional edge predicate.</param>
    public GraphQuery<TNeighbor, TEdgeIn> Both<TEdgeIn, TNeighbor>(Expression<Func<TEdgeIn, bool>>? edgeFilter = null)
        where TEdgeIn : class
        where TNeighbor : class
        => new(_source, _definition.With(BuildExpandStage<TEdgeIn>(ExpandDirection.Both, 1, 1, PathMode.Trail, edgeFilter, optional: false, typeof(TNeighbor))));

    /// <summary>Traverses relationships in either direction for a bounded variable-length range.</summary>
    /// <typeparam name="TEdgeIn">Relationship POCO type.</typeparam>
    /// <typeparam name="TNeighbor">Opposite node POCO type.</typeparam>
    /// <param name="minHops">Minimum hop count (at least 1).</param>
    /// <param name="maxHops">Maximum hop count.</param>
    /// <param name="mode">Trail (default) or Walk.</param>
    /// <param name="edgeFilter">Optional edge predicate.</param>
    public GraphQuery<TNeighbor, TEdgeIn> Both<TEdgeIn, TNeighbor>(int minHops, int maxHops, PathMode mode = PathMode.Trail, Expression<Func<TEdgeIn, bool>>? edgeFilter = null)
        where TEdgeIn : class
        where TNeighbor : class
        => new(_source, _definition.With(BuildExpandStage<TEdgeIn>(ExpandDirection.Both, minHops, maxHops, mode, edgeFilter, optional: false, typeof(TNeighbor))));

    /// <summary>Optional single outgoing hop; preserves the left row with HasMatch=false when no relationship matches. Must be the last hop in v1.0.</summary>
    /// <typeparam name="TEdgeIn">Relationship POCO type.</typeparam>
    /// <typeparam name="TTo">Target node POCO type.</typeparam>
    /// <param name="edgeFilter">Optional edge predicate.</param>
    public GraphQuery<GraphOptional<TNode, TEdgeIn, TTo>, TEdgeIn> OptionalOut<TEdgeIn, TTo>(Expression<Func<TEdgeIn, bool>>? edgeFilter = null)
        where TEdgeIn : class
        where TTo : class
    {
        var stage = BuildExpandStage<TEdgeIn>(ExpandDirection.Out, 1, 1, PathMode.Trail, edgeFilter, optional: true, typeof(TTo));
        return new GraphQuery<GraphOptional<TNode, TEdgeIn, TTo>, TEdgeIn>(_source, _definition.With(stage, new OptionalMaterializer<TNode, TEdgeIn, TTo>()));
    }

    /// <summary>Optional single incoming hop; preserves the left row with HasMatch=false when no relationship matches.</summary>
    /// <typeparam name="TEdgeIn">Relationship POCO type.</typeparam>
    /// <typeparam name="TFrom">Source node POCO type.</typeparam>
    /// <param name="edgeFilter">Optional edge predicate.</param>
    public GraphQuery<GraphOptional<TNode, TEdgeIn, TFrom>, TEdgeIn> OptionalIn<TEdgeIn, TFrom>(Expression<Func<TEdgeIn, bool>>? edgeFilter = null)
        where TEdgeIn : class
        where TFrom : class
    {
        var stage = BuildExpandStage<TEdgeIn>(ExpandDirection.In, 1, 1, PathMode.Trail, edgeFilter, optional: true, typeof(TFrom));
        return new GraphQuery<GraphOptional<TNode, TEdgeIn, TFrom>, TEdgeIn>(_source, _definition.With(stage, new OptionalMaterializer<TNode, TEdgeIn, TFrom>()));
    }

    /// <summary>Optional single hop in either direction; preserves the left row with HasMatch=false when no relationship matches.</summary>
    /// <typeparam name="TEdgeIn">Relationship POCO type.</typeparam>
    /// <typeparam name="TNeighbor">Opposite node POCO type.</typeparam>
    /// <param name="edgeFilter">Optional edge predicate.</param>
    public GraphQuery<GraphOptional<TNode, TEdgeIn, TNeighbor>, TEdgeIn> OptionalBoth<TEdgeIn, TNeighbor>(Expression<Func<TEdgeIn, bool>>? edgeFilter = null)
        where TEdgeIn : class
        where TNeighbor : class
    {
        var stage = BuildExpandStage<TEdgeIn>(ExpandDirection.Both, 1, 1, PathMode.Trail, edgeFilter, optional: true, typeof(TNeighbor));
        return new GraphQuery<GraphOptional<TNode, TEdgeIn, TNeighbor>, TEdgeIn>(_source, _definition.With(stage, new OptionalMaterializer<TNode, TEdgeIn, TNeighbor>()));
    }
    /// <summary>Orders rows by an engine-evaluated key expression.</summary>
    /// <typeparam name="TKey">Key type.</typeparam>
    /// <param name="keySelector">Key expression over mapped properties, arithmetic/string concatenation, or captured values.</param>
    public GraphQuery<TNode, TEdge> OrderBy<TKey>(Expression<Func<TNode, TKey>> keySelector)
        => AddOrder(keySelector, descending: false, thenBy: false);

    /// <summary>Orders rows descending by an engine-evaluated key expression.</summary>
    /// <typeparam name="TKey">Key type.</typeparam>
    /// <param name="keySelector">Key expression.</param>
    public GraphQuery<TNode, TEdge> OrderByDescending<TKey>(Expression<Func<TNode, TKey>> keySelector)
        => AddOrder(keySelector, descending: true, thenBy: false);

    /// <summary>Adds a secondary ascending order key after OrderBy/ThenBy.</summary>
    /// <typeparam name="TKey">Key type.</typeparam>
    /// <param name="keySelector">Key expression.</param>
    public GraphQuery<TNode, TEdge> ThenBy<TKey>(Expression<Func<TNode, TKey>> keySelector)
        => AddOrder(keySelector, descending: false, thenBy: true);

    /// <summary>Adds a secondary descending order key after OrderBy/ThenBy.</summary>
    /// <typeparam name="TKey">Key type.</typeparam>
    /// <param name="keySelector">Key expression.</param>
    public GraphQuery<TNode, TEdge> ThenByDescending<TKey>(Expression<Func<TNode, TKey>> keySelector)
        => AddOrder(keySelector, descending: true, thenBy: true);

    /// <summary>Removes duplicate result rows (by node/optional identity or projected value).</summary>
    public GraphQuery<TNode, TEdge> Distinct()
        => new(_source, _definition.With(new DistinctStage()));

    /// <summary>Skips the first <paramref name="count"/> result rows.</summary>
    /// <param name="count">Non-negative number of rows to skip.</param>
    public GraphQuery<TNode, TEdge> Skip(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        return new GraphQuery<TNode, TEdge>(_source, _definition.With(new SkipStage(count)));
    }

    /// <summary>Takes at most the first <paramref name="count"/> result rows.</summary>
    /// <param name="count">Non-negative maximum number of rows.</param>
    public GraphQuery<TNode, TEdge> Take(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        return new GraphQuery<TNode, TEdge>(_source, _definition.With(new TakeStage(count)));
    }

    /// <summary>Projects each filtered/ordered node row to a result value or DTO. Projection is applied after engine filtering/traversal/sorting.</summary>
    /// <typeparam name="TResult">Projection result type.</typeparam>
    /// <param name="selector">Projection expression over the node POCO.</param>
    public GraphQuery<TResult, TEdge> Select<TResult>(Expression<Func<TNode, TResult>> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        if (_definition.IsOptional)
            throw new QueryTranslationException("BRAID-QUERY-042", "Select cannot follow an optional hop in v1.0; call a terminal or project before OptionalOut.");
        if (_definition.HasProjection)
            throw new QueryTranslationException("BRAID-QUERY-043", "Select cannot be applied more than once.");
        var stage = ProjectionStage.Create(selector);
        return new GraphQuery<TResult, TEdge>(_source, _definition.With(stage));
    }

    /// <summary>Executes the query and materialises all result rows (bag semantics unless Distinct was applied).</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask<IReadOnlyList<TNode>> ToListAsync(CancellationToken cancellationToken = default)
    {
        var (view, rows) = ExecuteRows(cancellationToken);
        var result = new List<TNode>(rows.Count);
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            result.Add(QueryExecutor.MaterializeResult<TNode>(row, _definition, view));
        }

        return new ValueTask<IReadOnlyList<TNode>>(result);
    }

    /// <summary>Returns the first result row or default when none exists.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask<TNode?> FirstOrDefaultAsync(CancellationToken cancellationToken = default)
    {
        var (view, rows) = ExecuteRows(cancellationToken);
        if (rows.Count == 0) return new ValueTask<TNode?>(default(TNode));
        return new ValueTask<TNode?>(QueryExecutor.MaterializeResult<TNode>(rows[0], _definition, view));
    }

    /// <summary>Returns the single result row or default when none exists; throws when more than one row exists.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask<TNode?> SingleOrDefaultAsync(CancellationToken cancellationToken = default)
    {
        var (view, rows) = ExecuteRows(cancellationToken);
        if (rows.Count > 1) throw new InvalidOperationException("Sequence contains more than one element.");
        if (rows.Count == 0) return new ValueTask<TNode?>(default(TNode));
        return new ValueTask<TNode?>(QueryExecutor.MaterializeResult<TNode>(rows[0], _definition, view));
    }

    /// <summary>Counts result rows.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask<int> CountAsync(CancellationToken cancellationToken = default)
        => new(ExecuteRows(cancellationToken).Rows.Count);

    /// <summary>Counts result rows as a 64-bit integer.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask<long> LongCountAsync(CancellationToken cancellationToken = default)
        => new((long)ExecuteRows(cancellationToken).Rows.Count);

    /// <summary>Returns whether the query produces at least one result row.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask<bool> AnyAsync(CancellationToken cancellationToken = default)
        => new(ExecuteRows(cancellationToken).Rows.Count > 0);

    /// <summary>Returns whether any result row satisfies a client-side terminal predicate.</summary>
    /// <param name="predicate">Predicate over materialised results.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask<bool> AnyAsync(Func<TNode, bool> predicate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var (view, rows) = ExecuteRows(cancellationToken);
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (predicate(QueryExecutor.MaterializeResult<TNode>(row, _definition, view))) return new ValueTask<bool>(true);
        }

        return new ValueTask<bool>(false);
    }

    /// <summary>Returns whether every materialised result satisfies the terminal predicate (true for an empty result).</summary>
    /// <param name="predicate">Predicate over materialised results.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask<bool> AllAsync(Func<TNode, bool> predicate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var (view, rows) = ExecuteRows(cancellationToken);
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!predicate(QueryExecutor.MaterializeResult<TNode>(row, _definition, view))) return new ValueTask<bool>(false);
        }

        return new ValueTask<bool>(true);
    }

    /// <summary>Materialises paths for a traversal chain.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask<IReadOnlyList<GraphPath<TNode, TEdge>>> PathsAsync(CancellationToken cancellationToken = default)
    {
        if (_definition.IsOptional)
            throw new QueryTranslationException("BRAID-QUERY-030", "PathsAsync is not defined on optional-hop queries.");
        if (_definition.HasProjection)
            throw new QueryTranslationException("BRAID-QUERY-030", "PathsAsync must be called before Select projection.");
        var (view, rows) = ExecuteRows(cancellationToken);
        return new ValueTask<IReadOnlyList<GraphPath<TNode, TEdge>>>(QueryExecutor.MaterializePaths<TNode, TEdge>(rows, view));
    }

    /// <summary>Streams result rows asynchronously.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async IAsyncEnumerable<TNode> AsAsyncEnumerable([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var result = await ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var item in result)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return item;
        }
    }

    /// <summary>Returns the structured/text plan, index usage, estimates, and expression-shape cache key for this query.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public ValueTask<ExplainPlan> ExplainAsync(CancellationToken cancellationToken = default)
        => new(QueryExecutor.Explain(_definition, _source, cancellationToken));

    private (GraphSnapshot View, List<QueryRow> Rows) ExecuteRows(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var view = _source.GetQuerySnapshot();
        var rows = QueryExecutor.Execute(_definition, view, _source.MaxExpansionDepth, cancellationToken);
        return (view, rows);
    }

    private NodeTypeRuntime RequireNodeChain(string operation)
    {
        if (_definition.IsOptional)
            throw new QueryTranslationException("BRAID-QUERY-042", $"{operation} cannot follow OptionalOut/OptionalIn/OptionalBoth in v1.0; optional hops must be the last hop.");
        if (_definition.HasProjection)
            throw new QueryTranslationException("BRAID-QUERY-043", $"{operation} cannot follow Select projection; filter/order/traverse before projecting.");
        if (_source.Runtime.Model is null || !_source.Runtime.TryGetNodeType(typeof(TNode), out var type))
            throw new ModelValidationException("BRAID-MODEL-010", $"CLR type '{typeof(TNode).FullName}' is not a declared node type in this database model.");
        return type;
    }

    private GraphQuery<TNode, TEdge> AddOrder<TKey>(Expression<Func<TNode, TKey>> keySelector, bool descending, bool thenBy)
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        var type = RequireNodeChain(thenBy ? "ThenBy" : "OrderBy");
        var binding = new ParameterBinding(type);
        var translated = QueryExpressionTranslator.TranslateValueSelector(keySelector, binding, thenBy ? "ThenBy" : "OrderBy");
        var key = new OrderKey(translated, descending);
        if (!thenBy)
            return new GraphQuery<TNode, TEdge>(_source, _definition.With(new OrderStage([key])));
        if (_definition.Stages.Count == 0 || _definition.Stages[^1] is not OrderStage previous)
            throw new QueryTranslationException("BRAID-QUERY-044", "ThenBy must immediately follow OrderBy/OrderByDescending/ThenBy/ThenByDescending.");
        var keys = new List<OrderKey>(previous.Keys) { key };
        return new GraphQuery<TNode, TEdge>(_source, _definition.ReplaceLast(new OrderStage(keys)));
    }

    private ExpandStage BuildExpandStage<TEdgeIn>(
        ExpandDirection direction,
        int minHops,
        int maxHops,
        PathMode mode,
        Expression<Func<TEdgeIn, bool>>? edgeFilter,
        bool optional,
        Type resultType)
        where TEdgeIn : class
    {
        var nodeType = RequireNodeChain("Traversal");
        if (!_source.Runtime.TryGetRelationshipType(typeof(TEdgeIn), out var relationshipType))
            throw new ModelValidationException("BRAID-MODEL-011", $"CLR type '{typeof(TEdgeIn).FullName}' is not a declared relationship type in this database model.");
        if (minHops < 1 || maxHops < minHops)
            throw new QueryLimitException("BRAID-QUERY-020", $"Invalid hop bounds {minHops}..{maxHops}; require 1 <= minHops <= maxHops.");
        if (maxHops > _source.MaxExpansionDepth)
            throw new QueryLimitException("BRAID-QUERY-020", $"maxHops {maxHops} exceeds configured MaxExpansionDepth {_source.MaxExpansionDepth}.");
        if (mode is not (PathMode.Trail or PathMode.Walk))
            throw new QueryTranslationException("BRAID-QUERY-032", $"PathMode '{mode}' is not supported in v1.0; use Trail or Walk.");
        if (optional && (minHops != 1 || maxHops != 1))
            throw new QueryLimitException("BRAID-QUERY-021", "Optional hops support exactly one hop in v1.0.");

        var nodeClr = nodeType.ClrType;
        var resultClr = resultType;
        var allowed = direction switch
        {
            ExpandDirection.Out => nodeClr == relationshipType.SourceClrType && resultClr == relationshipType.TargetClrType,
            ExpandDirection.In => nodeClr == relationshipType.TargetClrType && resultClr == relationshipType.SourceClrType,
            _ => (nodeClr == relationshipType.SourceClrType && resultClr == relationshipType.TargetClrType)
                || (nodeClr == relationshipType.TargetClrType && resultClr == relationshipType.SourceClrType)
        };
        if (!allowed)
        {
            throw new QueryTranslationException(
                "BRAID-QUERY-040",
                $"{direction}<{typeof(TEdgeIn).Name},{resultType.Name}> from node type '{nodeType.Label}' does not match relationship endpoints '{relationshipType.SourceClrType.Name}' -> '{relationshipType.TargetClrType.Name}'.");
        }

        if (maxHops > 1 && (relationshipType.SourceClrType != relationshipType.TargetClrType || nodeClr != relationshipType.SourceClrType || resultClr != relationshipType.TargetClrType))
            throw new QueryTranslationException("BRAID-QUERY-041", "Multi-hop traversal requires a relationship whose source and target are the same node type as the current row.");

        ValueNode? edgePredicate = null;
        if (edgeFilter is not null)
        {
            var edgeBinding = new ParameterBinding(relationshipType);
            edgePredicate = QueryExpressionTranslator.TranslatePredicate(edgeFilter, edgeBinding, "EdgeFilter");
        }

        return new ExpandStage(direction, relationshipType, minHops, maxHops, optional ? PathMode.Trail : mode, edgePredicate, optional);
    }
}
