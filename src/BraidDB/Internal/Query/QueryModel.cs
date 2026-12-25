using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Text;
using BraidDB.Model;
using BraidDB.Values;

namespace BraidDB.Internal.Query;

internal interface IQuerySource
{
    GraphSnapshot GetQuerySnapshot();

    ModelRuntime Runtime { get; }

    int MaxExpansionDepth { get; }

    string ModelFingerprint { get; }
}

internal enum ExpandDirection
{
    Out = 0,
    In = 1,
    Both = 2
}

internal sealed class QueryRow
{
    public required NodeRecord Node { get; init; }
    public NodeRecord[] PathNodes { get; init; } = [];
    public RelationshipRecord[] PathEdges { get; init; } = [];
    public bool IsOptional { get; init; }
    public NodeRecord? OptionalTarget { get; init; }
    public RelationshipRecord? OptionalEdge { get; init; }
    public bool IsProjected { get; init; }
    public object? Projected { get; init; }
}

internal abstract class QueryStage
{
    public abstract void AppendShape(StringBuilder builder);
}

internal sealed class FilterStage : QueryStage
{
    public FilterStage(ValueNode predicate) => Predicate = predicate;

    public ValueNode Predicate { get; }

    public override void AppendShape(StringBuilder builder)
    {
        builder.Append("filter(");
        Predicate.AppendShape(builder);
        builder.Append(')');
    }
}

internal sealed class ExpandStage : QueryStage
{
    public ExpandStage(
        ExpandDirection direction,
        RelationshipTypeRuntime relationshipType,
        int minHops,
        int maxHops,
        PathMode mode,
        ValueNode? edgeFilter,
        bool optional)
    {
        Direction = direction;
        RelationshipType = relationshipType;
        MinHops = minHops;
        MaxHops = maxHops;
        Mode = mode;
        EdgeFilter = edgeFilter;
        Optional = optional;
    }

    public ExpandDirection Direction { get; }
    public RelationshipTypeRuntime RelationshipType { get; }
    public int MinHops { get; }
    public int MaxHops { get; }
    public PathMode Mode { get; }
    public ValueNode? EdgeFilter { get; }
    public bool Optional { get; }

    public override void AppendShape(StringBuilder builder)
    {
        builder.Append(Optional ? "optional:" : "expand:")
            .Append(Direction).Append(':')
            .Append(RelationshipType.TypeId).Append(':')
            .Append(MinHops).Append('-').Append(MaxHops).Append(':')
            .Append(Mode).Append(':');
        if (EdgeFilter is null) builder.Append('-');
        else EdgeFilter.AppendShape(builder);
    }
}

internal sealed record OrderKey(ValueNode Selector, bool Descending);

internal sealed class OrderStage : QueryStage
{
    public OrderStage(IReadOnlyList<OrderKey> keys) => Keys = keys.ToArray();

    public IReadOnlyList<OrderKey> Keys { get; }

    public override void AppendShape(StringBuilder builder)
    {
        builder.Append("order(");
        foreach (var key in Keys)
        {
            key.Selector.AppendShape(builder);
            builder.Append(key.Descending ? ":desc;" : ":asc;");
        }

        builder.Append(')');
    }
}

internal sealed class DistinctStage : QueryStage
{
    public override void AppendShape(StringBuilder builder) => builder.Append("distinct()");
}

internal sealed class ProjectionStage : QueryStage
{
    private readonly Func<GraphSnapshot, QueryRow, object?> _apply;
    private readonly string _shape;

    private ProjectionStage(Func<GraphSnapshot, QueryRow, object?> apply, Type resultType, string shape)
    {
        _apply = apply;
        ResultType = resultType;
        _shape = shape;
    }

    public Type ResultType { get; }

    public object? Apply(GraphSnapshot view, QueryRow row) => _apply(view, row);

    public override void AppendShape(StringBuilder builder) => builder.Append(_shape);

    [SuppressMessage("AOT", "IL3050:Calling members annotated with 'RequiresDynamicCodeAttribute' may break functionality when AOT compiling.", Justification = "Projection is evaluated with the expression interpreter over already-materialised rows; mapping and filtering remain generated/AOT-safe.")]
    [SuppressMessage("Trimming", "IL2026:Members annotated with 'RequiresUnreferencedCodeAttribute' may break functionality when trimming.", Justification = "Projection expressions are constructed by the caller's query code and interpreted over materialised POCOs.")]
    public static ProjectionStage Create<TNode, TResult>(Expression<Func<TNode, TResult>> selector)
    {
        var compiled = selector.Compile(preferInterpretation: true);
        var shape = "proj:" + BuildExpressionShape(selector.Body);
        return new ProjectionStage(
            (view, row) =>
            {
                var info = view.Runtime.GetNodeType(typeof(TNode));
                var node = (TNode)EntityMapping.Hydrate(info.Mapper, row.Node.Properties, info.Properties);
                return compiled(node);
            },
            typeof(TResult),
            shape);
    }

    public static string BuildExpressionShape(Expression expression)
    {
        var builder = new StringBuilder();
        AppendExpressionShape(expression, builder);
        return builder.ToString();
    }

    private static void AppendExpressionShape(Expression expression, StringBuilder builder)
    {
        switch (expression)
        {
            case ParameterExpression:
                builder.Append('$');
                break;
            case MemberExpression member:
                if (member.Expression is not null) AppendExpressionShape(member.Expression, builder);
                builder.Append('.').Append(member.Member.Name);
                break;
            case ConstantExpression constant:
                builder.Append("c:").Append(QueryValueConversions.ShapeTypeName(constant.Type));
                break;
            case UnaryExpression unary:
                builder.Append(unary.NodeType).Append('(');
                AppendExpressionShape(unary.Operand, builder);
                builder.Append(')');
                break;
            case BinaryExpression binary:
                builder.Append('(');
                AppendExpressionShape(binary.Left, builder);
                builder.Append(binary.NodeType);
                AppendExpressionShape(binary.Right, builder);
                builder.Append(')');
                break;
            case NewExpression creation:
                builder.Append("new:").Append(creation.Type.Name).Append('(');
                foreach (var argument in creation.Arguments) AppendExpressionShape(argument, builder);
                builder.Append(')');
                break;
            case MethodCallExpression call:
                if (call.Object is not null) AppendExpressionShape(call.Object, builder);
                builder.Append('.').Append(call.Method.Name).Append('(');
                foreach (var argument in call.Arguments) AppendExpressionShape(argument, builder);
                builder.Append(')');
                break;
            case ConditionalExpression conditional:
                builder.Append("cond(");
                AppendExpressionShape(conditional.Test, builder);
                builder.Append(',');
                AppendExpressionShape(conditional.IfTrue, builder);
                builder.Append(',');
                AppendExpressionShape(conditional.IfFalse, builder);
                builder.Append(')');
                break;
            default:
                builder.Append(expression.NodeType).Append(':').Append(QueryValueConversions.ShapeTypeName(expression.Type));
                break;
        }
    }
}

internal sealed class SkipStage : QueryStage
{
    public SkipStage(int count) => Count = count;

    public int Count { get; }

    public override void AppendShape(StringBuilder builder) => builder.Append("skip:").Append(Count);
}

internal sealed class TakeStage : QueryStage
{
    public TakeStage(int count) => Count = count;

    public int Count { get; }

    public override void AppendShape(StringBuilder builder) => builder.Append("take:").Append(Count);
}

internal interface IOptionalMaterializer
{
    object Materialize(GraphSnapshot view, QueryRow row);
}

internal sealed class OptionalMaterializer<TLeft, TEdge, TTarget> : IOptionalMaterializer
{
    public object Materialize(GraphSnapshot view, QueryRow row)
    {
        var runtime = view.Runtime;
        var leftInfo = runtime.GetNodeType(typeof(TLeft));
        var left = (TLeft)EntityMapping.Hydrate(leftInfo.Mapper, row.Node.Properties, leftInfo.Properties);
        if (row.OptionalTarget is null || row.OptionalEdge is null)
            return new GraphOptional<TLeft, TEdge, TTarget>(left, default!, default!);

        var targetInfo = runtime.GetNodeType(typeof(TTarget));
        var target = (TTarget)EntityMapping.Hydrate(targetInfo.Mapper, row.OptionalTarget.Properties, targetInfo.Properties);
        var edgeInfo = runtime.GetRelationshipType(typeof(TEdge));
        var edge = (TEdge)EntityMapping.Hydrate(edgeInfo.Mapper, row.OptionalEdge.Properties, edgeInfo.Properties);
        return new GraphOptional<TLeft, TEdge, TTarget>(left, target, edge);
    }
}

internal sealed class QueryDefinition
{
    private readonly ReadOnlyCollection<QueryStage> _stages;

    public QueryDefinition(NodeTypeRuntime sourceType, IReadOnlyList<QueryStage> stages, IOptionalMaterializer? optionalMaterializer)
    {
        SourceType = sourceType;
        _stages = new ReadOnlyCollection<QueryStage>(stages.ToArray());
        OptionalMaterializer = optionalMaterializer;
    }

    public NodeTypeRuntime SourceType { get; }
    public IReadOnlyList<QueryStage> Stages => _stages;
    public IOptionalMaterializer? OptionalMaterializer { get; }

    public bool HasProjection => _stages.Any(stage => stage is ProjectionStage);
    public bool IsOptional => _stages.Any(stage => stage is ExpandStage { Optional: true });
    public bool HasOrder => _stages.Any(stage => stage is OrderStage);

    public QueryDefinition With(QueryStage stage, IOptionalMaterializer? optionalMaterializer = null)
    {
        var stages = new List<QueryStage>(_stages) { stage };
        return new QueryDefinition(SourceType, stages, optionalMaterializer ?? OptionalMaterializer);
    }

    public QueryDefinition ReplaceLast(QueryStage stage)
    {
        if (_stages.Count == 0) throw new InvalidOperationException("There is no stage to replace.");
        var stages = new List<QueryStage>(_stages);
        stages[^1] = stage;
        return new QueryDefinition(SourceType, stages, OptionalMaterializer);
    }
}

internal sealed class QueryPlanResult
{
    public QueryPlanResult(ExplainPlan plan, string cacheKey)
    {
        Plan = plan;
        CacheKey = cacheKey;
    }

    public ExplainPlan Plan { get; }
    public string CacheKey { get; }
}

internal static class QueryExecutor
{
    public static List<QueryRow> Execute(QueryDefinition definition, IQuerySource source, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var view = source.GetQuerySnapshot();
        return Execute(definition, view, source.MaxExpansionDepth, cancellationToken);
    }

    public static List<QueryRow> Execute(QueryDefinition definition, GraphSnapshot view, int maxExpansionDepth, CancellationToken cancellationToken)
    {
        var rows = CreateInitialRows(definition, view);
        foreach (var stage in definition.Stages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (stage)
            {
                case FilterStage filter:
                    rows = ExecuteFilter(rows, filter, cancellationToken);
                    break;
                case ExpandStage expand:
                    rows = ExecuteExpand(rows, expand, view, maxExpansionDepth, cancellationToken);
                    break;
                case OrderStage order:
                    rows = ExecuteOrder(rows, order, cancellationToken);
                    break;
                case DistinctStage:
                    rows = ExecuteDistinct(rows);
                    break;
                case ProjectionStage projection:
                    var projected = new List<QueryRow>(rows.Count);
                    foreach (var row in rows)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        projected.Add(new QueryRow
                        {
                            Node = row.Node,
                            PathNodes = row.PathNodes,
                            PathEdges = row.PathEdges,
                            IsProjected = true,
                            Projected = projection.Apply(view, row)
                        });
                    }

                    rows = projected;
                    break;
                case SkipStage skip:
                    rows = rows.Skip(skip.Count).ToList();
                    break;
                case TakeStage take:
                    rows = rows.Take(take.Count).ToList();
                    break;
                default:
                    throw new InvalidOperationException($"Unknown query stage {stage.GetType().Name}.");
            }
        }

        return rows;
    }

    public static TNode MaterializeResult<TNode>(QueryRow row, QueryDefinition definition, GraphSnapshot view)
    {
        if (row.IsProjected) return (TNode)row.Projected!;
        if (definition.OptionalMaterializer is not null)
            return (TNode)definition.OptionalMaterializer.Materialize(view, row);
        return HydrateNode<TNode>(view, row.Node);
    }

    public static TNode HydrateNode<TNode>(GraphSnapshot view, NodeRecord node)
    {
        var info = view.Runtime.GetNodeType(typeof(TNode));
        return (TNode)EntityMapping.Hydrate(info.Mapper, node.Properties, info.Properties);
    }

    public static TEdge HydrateRelationship<TEdge>(GraphSnapshot view, RelationshipRecord relationship)
    {
        var info = view.Runtime.GetRelationshipType(typeof(TEdge));
        return (TEdge)EntityMapping.Hydrate(info.Mapper, relationship.Properties, info.Properties);
    }

    public static IReadOnlyList<GraphPath<TNode, TEdge>> MaterializePaths<TNode, TEdge>(IReadOnlyList<QueryRow> rows, GraphSnapshot view)
    {
        var nodeInfo = view.Runtime.GetNodeType(typeof(TNode));
        var isUntypedEdge = typeof(TEdge) == typeof(object);
        RelationshipTypeRuntime? relationshipInfo = null;
        var result = new List<GraphPath<TNode, TEdge>>(rows.Count);
        foreach (var row in rows)
        {
            if (row.IsProjected || row.IsOptional)
                throw new QueryTranslationException("BRAID-QUERY-030", "PathsAsync is only defined on non-optional traversal chains of mapped node types.");
            var nodes = new TNode[row.PathNodes.Length];
            for (var i = 0; i < nodes.Length; i++)
            {
                var record = row.PathNodes[i];
                if (record.PrimaryLabelId != nodeInfo.PrimaryLabelId)
                    throw new QueryTranslationException("BRAID-QUERY-030", $"PathsAsync requires every node in a path to be node type '{nodeInfo.Label}'.");
                nodes[i] = (TNode)EntityMapping.Hydrate(nodeInfo.Mapper, record.Properties, nodeInfo.Properties);
            }

            var edges = new TEdge[row.PathEdges.Length];
            if (edges.Length > 0 && isUntypedEdge)
                throw new QueryTranslationException("BRAID-QUERY-031", "PathsAsync requires a traversal relationship type; call Out/In/Both before PathsAsync.");
            for (var i = 0; i < edges.Length; i++)
            {
                var record = row.PathEdges[i];
                relationshipInfo ??= view.Runtime.GetRelationshipType(typeof(TEdge));
                if (record.TypeId != relationshipInfo.TypeId)
                    throw new QueryTranslationException("BRAID-QUERY-031", $"PathsAsync requires every relationship in a path to be relationship type '{relationshipInfo.Type}'.");
                edges[i] = (TEdge)EntityMapping.Hydrate(relationshipInfo.Mapper, record.Properties, relationshipInfo.Properties);
            }

            result.Add(new GraphPath<TNode, TEdge>(nodes, edges));
        }

        return result;
    }

    private static List<QueryRow> CreateInitialRows(QueryDefinition definition, GraphSnapshot view)
    {
        var rows = new List<QueryRow>();
        var sourceType = definition.SourceType;
        if (definition.Stages.Count > 0 && definition.Stages[0] is FilterStage first)
        {
            if (TryExtractKeyConstraint(first.Predicate, sourceType, out var key))
            {
                if (view.TryGetNodeIdByKey(sourceType.PrimaryLabelId, key, out var nodeId) && view.TryGetNode(nodeId, out var node))
                    rows.Add(CreateNodeRow(node));
                return rows;
            }

            var seek = PropertyIndexAnalyzer.Find(first.Predicate, sourceType);
            if (seek is not null)
            {
                foreach (var nodeId in seek.Execute(view))
                {
                    if (view.TryGetNode(nodeId, out var node) && node.PrimaryLabelId == sourceType.PrimaryLabelId)
                        rows.Add(CreateNodeRow(node));
                }

                return rows;
            }
        }

        foreach (var node in view.GetNodesWithLabel(sourceType.PrimaryLabelId))
        {
            if (node.PrimaryLabelId == sourceType.PrimaryLabelId) rows.Add(CreateNodeRow(node));
        }

        return rows;
    }

    private static QueryRow CreateNodeRow(NodeRecord node)
        => new() { Node = node, PathNodes = [node], PathEdges = [] };

    public static bool TryExtractKeyConstraint(ValueNode predicate, NodeTypeRuntime sourceType, out GraphValue key)
    {
        if (predicate is CompareNode { Operator: ExpressionType.Equal } compare)
        {
            if (TryGetProperty(compare.Left, out var leftProperty) && !leftProperty.IsRelationship
                && leftProperty.Property.Id == sourceType.KeyProperty.Id && compare.Right is ConstantValueNode right && !right.Value.IsNull)
            {
                key = right.Value.Value;
                return true;
            }

            if (TryGetProperty(compare.Right, out var rightProperty) && !rightProperty.IsRelationship
                && rightProperty.Property.Id == sourceType.KeyProperty.Id && compare.Left is ConstantValueNode left && !left.Value.IsNull)
            {
                key = left.Value.Value;
                return true;
            }
        }

        if (predicate is BoolBinaryNode { Operator: ExpressionType.AndAlso } and)
            return TryExtractKeyConstraint(and.Left, sourceType, out key) || TryExtractKeyConstraint(and.Right, sourceType, out key);
        key = default;
        return false;

        static bool TryGetProperty(ValueNode node, out PropertyValueNode property)
        {
            if (node is PropertyValueNode p)
            {
                property = p;
                return true;
            }

            property = null!;
            return false;
        }
    }

    private static List<QueryRow> ExecuteFilter(List<QueryRow> rows, FilterStage filter, CancellationToken cancellationToken)
    {
        var result = new List<QueryRow>(rows.Count);
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var context = new EvalContext(row.Node);
            if (QueryExpressions.EvaluatePredicate(filter.Predicate, context)) result.Add(row);
        }

        return result;
    }

    private static List<QueryRow> ExecuteExpand(
        List<QueryRow> rows,
        ExpandStage stage,
        GraphSnapshot view,
        int maxExpansionDepth,
        CancellationToken cancellationToken)
    {
        if (stage.MinHops < 1 || stage.MaxHops < stage.MinHops)
            throw new QueryLimitException("BRAID-QUERY-020", $"Invalid hop bounds {stage.MinHops}..{stage.MaxHops}; require 1 <= minHops <= maxHops.");
        if (stage.MaxHops > maxExpansionDepth)
            throw new QueryLimitException("BRAID-QUERY-020", $"maxHops {stage.MaxHops} exceeds configured MaxExpansionDepth {maxExpansionDepth}.");
        if (stage.Mode is not (PathMode.Trail or PathMode.Walk))
            throw new QueryTranslationException("BRAID-QUERY-032", $"PathMode '{stage.Mode}' is not supported in v1.0; use Trail or Walk.");

        if (stage.Optional) return ExecuteOptional(rows, stage, view, cancellationToken);

        var result = new List<QueryRow>();
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var frontier = new List<Cursor> { new(row.Node, row.PathNodes, row.PathEdges) };
            for (var hop = 1; hop <= stage.MaxHops && frontier.Count > 0; hop++)
            {
                var next = new List<Cursor>();
                foreach (var cursor in frontier)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach (var (edge, neighbor) in EnumerateTraversals(view, cursor.Current, stage))
                    {
                        if (stage.Mode == PathMode.Trail && ContainsEdge(cursor.Edges, edge.Id)) continue;
                        if (stage.EdgeFilter is not null && !QueryExpressions.EvaluatePredicate(stage.EdgeFilter, new EvalContext(edge))) continue;
                        var expanded = cursor.Append(edge, neighbor);
                        next.Add(expanded);
                        if (hop >= stage.MinHops)
                        {
                            result.Add(new QueryRow
                            {
                                Node = neighbor,
                                PathNodes = expanded.Nodes,
                                PathEdges = expanded.Edges
                            });
                        }
                    }
                }

                frontier = next;
            }
        }

        return result;
    }

    private static List<QueryRow> ExecuteOptional(
        List<QueryRow> rows,
        ExpandStage stage,
        GraphSnapshot view,
        CancellationToken cancellationToken)
    {
        if (stage.MinHops != 1 || stage.MaxHops != 1)
            throw new QueryLimitException("BRAID-QUERY-021", "Optional hops support exactly one hop in v1.0.");
        var result = new List<QueryRow>();
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var matched = false;
            foreach (var (edge, neighbor) in EnumerateTraversals(view, row.Node, stage))
            {
                if (stage.EdgeFilter is not null && !QueryExpressions.EvaluatePredicate(stage.EdgeFilter, new EvalContext(edge))) continue;
                matched = true;
                result.Add(new QueryRow
                {
                    Node = row.Node,
                    PathNodes = row.PathNodes,
                    PathEdges = row.PathEdges,
                    IsOptional = true,
                    OptionalTarget = neighbor,
                    OptionalEdge = edge
                });
            }

            if (!matched)
            {
                result.Add(new QueryRow
                {
                    Node = row.Node,
                    PathNodes = row.PathNodes,
                    PathEdges = row.PathEdges,
                    IsOptional = true
                });
            }
        }

        return result;
    }

    private static IEnumerable<(RelationshipRecord Edge, NodeRecord Neighbor)> EnumerateTraversals(
        GraphSnapshot view,
        NodeRecord current,
        ExpandStage stage)
    {
        var typeId = stage.RelationshipType.TypeId;
        var edgeIds = stage.Direction switch
        {
            ExpandDirection.Out => view.GetOutgoing(current.Id, typeId),
            ExpandDirection.In => view.GetIncoming(current.Id, typeId),
            _ => view.GetIncident(current.Id, typeId)
        };

        foreach (var edgeId in edgeIds)
        {
            if (!view.TryGetRelationship(edgeId, out var edge)) continue;
            var neighborId = stage.Direction switch
            {
                ExpandDirection.Out => edge.Target,
                ExpandDirection.In => edge.Source,
                _ => edge.Source == current.Id ? edge.Target : edge.Source
            };
            if (view.TryGetNode(neighborId, out var neighbor)) yield return (edge, neighbor);
        }
    }

    private static bool ContainsEdge(RelationshipRecord[] edges, RelationshipId id)
    {
        for (var i = 0; i < edges.Length; i++)
        {
            if (edges[i].Id == id) return true;
        }

        return false;
    }

    private static List<QueryRow> ExecuteOrder(List<QueryRow> rows, OrderStage stage, CancellationToken cancellationToken)
    {
        if (rows.Count <= 1) return rows;
        var keyed = new List<(QueryRow Row, EvalValue[] Keys, int Index)>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = rows[i];
            if (row.IsProjected || row.IsOptional)
                throw new QueryTranslationException("BRAID-QUERY-033", "OrderBy requires node rows before Select/OptionalOut.");
            var context = new EvalContext(row.Node);
            var keys = new EvalValue[stage.Keys.Count];
            for (var keyIndex = 0; keyIndex < keys.Length; keyIndex++)
                keys[keyIndex] = stage.Keys[keyIndex].Selector.Evaluate(context);
            keyed.Add((row, keys, i));
        }

        keyed.Sort((left, right) =>
        {
            for (var i = 0; i < stage.Keys.Count; i++)
            {
                var a = left.Keys[i];
                var b = right.Keys[i];
                int comparison;
                if (a.IsNull || b.IsNull)
                    comparison = a.IsNull && b.IsNull ? 0 : a.IsNull ? -1 : 1;
                else
                    comparison = a.Value.CompareTo(b.Value);
                if (comparison != 0) return stage.Keys[i].Descending ? -comparison : comparison;
            }

            return left.Index.CompareTo(right.Index);
        });
        return keyed.Select(item => item.Row).ToList();
    }

    private static List<QueryRow> ExecuteDistinct(List<QueryRow> rows)
    {
        var seen = new HashSet<DistinctKey>();
        var result = new List<QueryRow>(rows.Count);
        foreach (var row in rows)
        {
            DistinctKey key;
            if (row.IsProjected) key = new DistinctKey(0, 0, row.Projected);
            else if (row.IsOptional) key = new DistinctKey(row.Node.Id.Value + 1, row.OptionalEdge?.Id.Value ?? 0, null);
            else key = new DistinctKey(row.Node.Id.Value + 1, 0, null);
            if (seen.Add(key)) result.Add(row);
        }

        return result;
    }

    private readonly struct DistinctKey : IEquatable<DistinctKey>
    {
        private readonly ulong _node;
        private readonly ulong _edge;
        private readonly object? _value;

        public DistinctKey(ulong node, ulong edge, object? value)
        {
            _node = node;
            _edge = edge;
            _value = value;
        }

        public bool Equals(DistinctKey other)
            => _node == other._node && _edge == other._edge && Equals(_value, other._value);

        public override bool Equals(object? obj) => obj is DistinctKey other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(_node, _edge, _value);
    }

    private readonly struct Cursor
    {
        public Cursor(NodeRecord current, NodeRecord[] nodes, RelationshipRecord[] edges)
        {
            Current = current;
            Nodes = nodes;
            Edges = edges;
        }

        public NodeRecord Current { get; }
        public NodeRecord[] Nodes { get; }
        public RelationshipRecord[] Edges { get; }

        public Cursor Append(RelationshipRecord edge, NodeRecord neighbor)
        {
            var nodes = new NodeRecord[Nodes.Length + 1];
            Array.Copy(Nodes, nodes, Nodes.Length);
            nodes[^1] = neighbor;
            var edges = new RelationshipRecord[Edges.Length + 1];
            Array.Copy(Edges, edges, Edges.Length);
            edges[^1] = edge;
            return new Cursor(neighbor, nodes, edges);
        }
    }

    public static ExplainPlan Explain(QueryDefinition definition, IQuerySource source, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var view = source.GetQuerySnapshot();
        return QueryPlanner.Explain(definition, source, view, source.ModelFingerprint, source.MaxExpansionDepth);
    }

    public static List<(NodeRecord[] Nodes, RelationshipRecord[] Edges)> ShortestPaths(
        GraphSnapshot view,
        NodeTypeRuntime nodeType,
        RelationshipTypeRuntime relationshipType,
        GraphValue sourceKey,
        GraphValue targetKey,
        int maxHops,
        int maxResults,
        ShortestPathKind kind,
        int maxExpansionDepth,
        CancellationToken cancellationToken)
    {
        if (maxHops < 1) throw new QueryLimitException("BRAID-QUERY-020", "Shortest path maxHops must be at least 1.");
        if (maxHops > maxExpansionDepth)
            throw new QueryLimitException("BRAID-QUERY-020", $"Shortest path maxHops {maxHops} exceeds configured MaxExpansionDepth {maxExpansionDepth}.");
        if (maxResults < 1 || maxResults > 1_000_000)
            throw new QueryLimitException("BRAID-QUERY-022", "Shortest path result cap must be between 1 and 1,000,000.");
        if (kind is not (ShortestPathKind.Any or ShortestPathKind.All))
            throw new QueryTranslationException("BRAID-QUERY-032", $"ShortestPathKind '{kind}' is not supported.");

        var result = new List<(NodeRecord[] Nodes, RelationshipRecord[] Edges)>();
        if (!view.TryGetNodeIdByKey(nodeType.PrimaryLabelId, sourceKey, out var sourceId)
            || !view.TryGetNodeIdByKey(nodeType.PrimaryLabelId, targetKey, out var targetId)
            || !view.TryGetNode(sourceId, out var sourceNode)
            || !view.TryGetNode(targetId, out var targetNode))
            return result;

        if (sourceId == targetId)
        {
            result.Add(([sourceNode], []));
            return result;
        }

        var distances = new Dictionary<NodeId, int> { [sourceId] = 0 };
        var queue = new Queue<NodeId>();
        queue.Enqueue(sourceId);
        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var currentId = queue.Dequeue();
            var distance = distances[currentId];
            if (distance >= maxHops) continue;
            foreach (var edgeId in view.GetOutgoing(currentId, relationshipType.TypeId))
            {
                if (!view.TryGetRelationship(edgeId, out var edge)) continue;
                var nextId = edge.Target;
                if (distances.ContainsKey(nextId)) continue;
                distances[nextId] = distance + 1;
                if (kind == ShortestPathKind.Any && nextId == targetId)
                {
                    var path = BuildPathFromDistances(view, sourceId, targetId, distances, relationshipType);
                    result.Add(path);
                    return result;
                }

                if (distance + 1 < maxHops) queue.Enqueue(nextId);
            }
        }

        if (!distances.ContainsKey(targetId)) return result;
        var currentNodes = new List<NodeRecord> { sourceNode };
        var currentEdges = new List<RelationshipRecord>();
        CollectAllShortestPaths(view, targetId, relationshipType, distances, currentNodes, currentEdges, result, maxResults, cancellationToken);
        return result;
    }

    private static (NodeRecord[] Nodes, RelationshipRecord[] Edges) BuildPathFromDistances(
        GraphSnapshot view,
        NodeId sourceId,
        NodeId targetId,
        Dictionary<NodeId, int> distances,
        RelationshipTypeRuntime relationshipType)
    {
        // Deterministic BFS parent: walk backwards by scanning incoming edges of the type whose predecessor is one hop closer.
        var reversedNodes = new List<NodeId> { targetId };
        var reversedEdges = new List<RelationshipRecord>();
        var current = targetId;
        while (current != sourceId)
        {
            var currentDistance = distances[current];
            RelationshipRecord? parent = null;
            foreach (var edgeId in view.GetIncoming(current, relationshipType.TypeId))
            {
                if (!view.TryGetRelationship(edgeId, out var candidate)) continue;
                if (distances.TryGetValue(candidate.Source, out var sourceDistance) && sourceDistance == currentDistance - 1)
                {
                    if (parent is null || candidate.Id.Value < parent.Id.Value || (candidate.Id.Value == parent.Id.Value && candidate.Source.Value < parent.Source.Value))
                        parent = candidate;
                }
            }

            if (parent is null) throw new InvalidOperationException("BFS predecessor chain is missing.");
            reversedEdges.Add(parent);
            current = parent.Source;
            reversedNodes.Add(current);
        }

        reversedNodes.Reverse();
        reversedEdges.Reverse();
        var nodes = reversedNodes.Select(id => view.TryGetNode(id, out var node) ? node : throw new InvalidOperationException("Path node is missing.")).ToArray();
        return (nodes, reversedEdges.ToArray());
    }

    private static void CollectAllShortestPaths(
        GraphSnapshot view,
        NodeId targetId,
        RelationshipTypeRuntime relationshipType,
        Dictionary<NodeId, int> distances,
        List<NodeRecord> currentNodes,
        List<RelationshipRecord> currentEdges,
        List<(NodeRecord[] Nodes, RelationshipRecord[] Edges)> result,
        int maxResults,
        CancellationToken cancellationToken)
    {
        if (result.Count >= maxResults) return;
        cancellationToken.ThrowIfCancellationRequested();
        var currentId = currentNodes[^1].Id;
        if (currentId == targetId)
        {
            result.Add((currentNodes.ToArray(), currentEdges.ToArray()));
            return;
        }

        var currentDistance = distances[currentId];
        foreach (var edgeId in view.GetOutgoing(currentId, relationshipType.TypeId))
        {
            if (result.Count >= maxResults) return;
            if (!view.TryGetRelationship(edgeId, out var edge)) continue;
            if (!distances.TryGetValue(edge.Target, out var nextDistance) || nextDistance != currentDistance + 1) continue;
            if (!view.TryGetNode(edge.Target, out var nextNode)) continue;
            currentNodes.Add(nextNode);
            currentEdges.Add(edge);
            CollectAllShortestPaths(view, targetId, relationshipType, distances, currentNodes, currentEdges, result, maxResults, cancellationToken);
            currentEdges.RemoveAt(currentEdges.Count - 1);
            currentNodes.RemoveAt(currentNodes.Count - 1);
        }
    }
}

internal static class QueryPlanner
{
    public static ExplainPlan Explain(QueryDefinition definition, IQuerySource source, GraphSnapshot view, string? fingerprint, int maxExpansionDepth)
    {
        fingerprint ??= source.ModelFingerprint;
        ExplainOperator current;
        var sourceType = definition.SourceType;
        var consumedFirstFilter = false;
        IndexSeekMatch? propertySeek = null;
        var firstStage = definition.Stages.Count > 0 ? definition.Stages[0] as FilterStage : null;
        if (firstStage is not null && QueryExecutor.TryExtractKeyConstraint(firstStage.Predicate, sourceType, out _))
        {
            current = new ExplainOperator("NodeByKey", $"node type '{sourceType.Label}' by key '{sourceType.KeyProperty.Name}'", $"key:{sourceType.Label}:{sourceType.KeyProperty.Name}", 1);
            consumedFirstFilter = firstStage.Predicate is CompareNode { Operator: ExpressionType.Equal };
        }
        else if (firstStage is not null && (propertySeek = PropertyIndexAnalyzer.Find(firstStage.Predicate, sourceType)) is not null)
        {
            current = new ExplainOperator("NodeIndexSeek", propertySeek.Detail, propertySeek.IndexName, propertySeek.EstimateRows(view));
            consumedFirstFilter = propertySeek.Exact;
        }
        else
        {
            var count = view.GetNodesWithLabel(sourceType.PrimaryLabelId).LongCount(node => node.PrimaryLabelId == sourceType.PrimaryLabelId);
            current = new ExplainOperator("NodeLabelScan", $"node type '{sourceType.Label}'", $"label:{sourceType.Label}", count);
        }

        var cacheKey = new StringBuilder();
        cacheKey.Append("model=").Append(fingerprint).Append(";src=").Append(sourceType.Label).Append(';');
        if (propertySeek is not null)
            cacheKey.Append("seek:").Append(propertySeek.IndexName).Append(':').Append(propertySeek.Kind).Append(';');
        else if (current.Kind == "NodeByKey")
            cacheKey.Append("seek:key:").Append(sourceType.Label).Append(':').Append(sourceType.KeyProperty.Name).Append(';');
        for (var stageIndex = 0; stageIndex < definition.Stages.Count; stageIndex++)
        {
            var stage = definition.Stages[stageIndex];
            if (stageIndex == 0 && consumedFirstFilter && stage is FilterStage) continue;
            switch (stage)
            {
                case FilterStage filter:
                    current = new ExplainOperator("Filter", QueryExpressions.Shape(filter.Predicate), null, current.EstimatedRows, [current]);
                    break;
                case ExpandStage expand:
                    if (expand.MinHops < 1 || expand.MaxHops < expand.MinHops || expand.MaxHops > maxExpansionDepth)
                        throw new QueryLimitException("BRAID-QUERY-020", $"Expansion bounds {expand.MinHops}..{expand.MaxHops} are invalid or exceed configured MaxExpansionDepth {maxExpansionDepth}.");
                    if (expand.Mode is not (PathMode.Trail or PathMode.Walk))
                        throw new QueryTranslationException("BRAID-QUERY-032", $"PathMode '{expand.Mode}' is not supported in v1.0; use Trail or Walk.");
                    var edgeDetail = expand.EdgeFilter is null ? string.Empty : $" edgeFilter={QueryExpressions.Shape(expand.EdgeFilter)}";
                    var detail = $"{expand.Direction} {expand.RelationshipType.Type} hops {expand.MinHops}..{expand.MaxHops} {expand.Mode}{edgeDetail}";
                    current = new ExplainOperator(
                        expand.Optional ? "OptionalExpand" : "Expand",
                        detail,
                        $"adjacency:{expand.Direction}:{expand.RelationshipType.Type}",
                        null,
                        [current]);
                    break;
                case OrderStage order:
                    var keyDetail = string.Join(", ", order.Keys.Select(key => QueryExpressions.Shape(key.Selector) + (key.Descending ? " DESC" : " ASC")));
                    current = new ExplainOperator("Sort", keyDetail, null, null, [current]);
                    break;
                case DistinctStage:
                    current = new ExplainOperator("Distinct", string.Empty, null, null, [current]);
                    break;
                case ProjectionStage projection:
                    current = new ExplainOperator("Project", $"=> {projection.ResultType.Name}", null, null, [current]);
                    break;
                case SkipStage skip:
                    current = new ExplainOperator("Limit", $"skip {skip.Count}", null, null, [current]);
                    break;
                case TakeStage take:
                    current = new ExplainOperator("Limit", $"take {take.Count}", null, null, [current]);
                    break;
            }

            cacheKey.Append(StageShape(stage)).Append(';');
        }

        var text = new StringBuilder();
        AppendText(current, 0, text);
        return new ExplainPlan([current], text.ToString().TrimEnd(), cacheKey.ToString());
    }

    private static string StageShape(QueryStage stage)
    {
        var builder = new StringBuilder();
        stage.AppendShape(builder);
        return builder.ToString();
    }

    private static void AppendText(ExplainOperator op, int depth, StringBuilder builder)
    {
        builder.Append(' ', depth * 2).Append(op.Kind);
        if (!string.IsNullOrEmpty(op.Detail)) builder.Append(' ').Append(op.Detail);
        if (op.IndexName is not null) builder.Append(" [index=").Append(op.IndexName).Append(']');
        if (op.EstimatedRows is { } rows) builder.Append(" [rows~").Append(rows).Append(']');
        builder.AppendLine();
        foreach (var child in op.Children) AppendText(child, depth + 1, builder);
    }
}
