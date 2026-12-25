using System.Globalization;
using System.Text;
using BraidDB.Internal;
using BraidDB.Model;
using BraidDB.Values;

namespace BraidDB.Query;

internal static class TextQueryPlanner
{
    public static ExplainPlan Explain(
        QueryStatement statement,
        GraphSnapshot view,
        ModelRuntime runtime,
        QueryExecutionOptions options,
        IReadOnlyDictionary<string, QVal> parameters,
        string modelFingerprint)
    {
        ExplainOperator? current = null;
        var firstMatchSeen = false;
        foreach (var clause in statement.Clauses)
        {
            switch (clause)
            {
                case MatchClause match:
                    foreach (var pattern in match.Patterns)
                    {
                        if (!firstMatchSeen)
                        {
                            current = BuildAnchor(pattern.Part.Start, view, runtime, parameters, options);
                            firstMatchSeen = true;
                            if (match.Where is not null && TryBuildWhereSeek(match.Where, pattern.Part.Start, view, runtime, parameters, out var whereSeek))
                                current = whereSeek!;
                        }
                        else
                        {
                            current = Wrap("Filter", "additional pattern join", null, null, current);
                        }

                        foreach (var (relationship, _) in pattern.Part.Steps)
                        {
                            var direction = relationship.Direction switch
                            {
                                PatternDirection.Out => "Out",
                                PatternDirection.In => "In",
                                _ => "Both"
                            };
                            var typeName = RelationshipTypeDisplay(relationship);
                            var isShortest = match.Search != PatternSearch.None && relationship.Quantifier is not null;
                            var kind = isShortest ? "ShortestPath" : match.Optional ? "OptionalExpand" : "Expand";
                            var bounds = relationship.Quantifier is null
                                ? "1..1"
                                : $"{(relationship.Quantifier.Min ?? 1).ToString(CultureInfo.InvariantCulture)}..{(relationship.Quantifier.Max is { } max ? max.ToString(CultureInfo.InvariantCulture) : "*")}";
                            var mode = relationship.Mode ?? (isShortest ? PathMode.Trail : match.DefaultMode);
                            var details = $"{direction} {typeName} hops {bounds} {mode}";
                            if (match.Search != PatternSearch.None) details += $" search={match.Search}";
                            if (relationship.Where is not null) details += " edgeFilter=" + ExpressionShape(relationship.Where);
                            current = Wrap(kind, details, $"adjacency:{direction}:{typeName}", null, current);
                        }
                    }

                    if (match.Where is not null)
                        current = Wrap("Filter", ExpressionShape(match.Where), null, null, current);
                    break;
                case InsertClause insert:
                    foreach (var pattern in insert.Patterns)
                    {
                        current = Wrap("InsertNode", "create node", null, null, current);
                        foreach (var (relationship, node) in pattern.Part.Steps)
                        {
                            current = Wrap("InsertNode", "create node", null, null, current);
                            current = Wrap("InsertRelationship", RelationshipTypeDisplay(relationship), null, null, current);
                            _ = node;
                        }
                    }

                    break;
                case SetClause set:
                    foreach (var item in set.Items)
                    {
                        current = item is SetPropertyItem
                            ? Wrap("SetProperty", "property assignment", null, null, current)
                            : Wrap("AddLabel", "node label", null, null, current);
                    }

                    break;
                case RemoveClause remove:
                    foreach (var item in remove.Items)
                    {
                        current = item is RemovePropertyItem
                            ? Wrap("RemoveProperty", "property removal", null, null, current)
                            : Wrap("RemoveLabel", "node label removal", null, null, current);
                    }

                    break;
                case DeleteClause delete:
                    current = Wrap(delete.Detach ? "DetachDelete" : "Delete", string.Join(",", delete.Variables), null, null, current);
                    break;
                case ReturnClause ret:
                    if (ret.OrderBy.Count > 0)
                        current = Wrap("Sort", string.Join(",", ret.OrderBy.Select(order => ExpressionShape(order.Expression) + (order.Descending ? " DESC" : " ASC"))), null, null, current);
                    if (ret.Distinct)
                        current = Wrap("Distinct", string.Empty, null, null, current);
                    if (ret.GroupBy.Count > 0 || ret.Items.Any(item => ContainsAggregate(item.Expression)))
                        current = Wrap("Aggregate", string.Join(",", ret.GroupBy.Select(ExpressionShape)), null, null, current);
                    current = Wrap("Project", string.Join(",", ret.Items.Select(item => item.Alias)), null, null, current);
                    if (ret.Skip is not null || ret.Limit is not null)
                        current = Wrap("Limit", (ret.Skip is null ? string.Empty : "skip") + (ret.Skip is not null && ret.Limit is not null ? "+" : string.Empty) + (ret.Limit is null ? string.Empty : "take"), null, null, current);
                    break;
            }
        }

        current ??= new ExplainOperator("Empty", string.Empty, null, 0);
        var text = new StringBuilder();
        AppendText(current, 0, text);
        return new ExplainPlan([current], text.ToString().TrimEnd(), BuildCacheKey(statement, modelFingerprint));
    }

    private static bool TryBuildWhereSeek(
        QExpr where,
        NodePattern startNode,
        GraphSnapshot view,
        ModelRuntime runtime,
        IReadOnlyDictionary<string, QVal> parameters,
        out ExplainOperator? seek)
    {
        seek = null;
        if (startNode.Variable is null) return false;
        NodeTypeRuntime? mappedType = null;
        foreach (var labelTest in startNode.Labels)
        {
            foreach (var alternative in labelTest.Alternatives)
            {
                if (runtime.TryGetLabelId(alternative, out var labelId))
                {
                    mappedType = runtime.FindNodeTypeByPrimaryLabel(labelId);
                    if (mappedType is not null) break;
                }
            }

            if (mappedType is not null) break;
        }

        if (mappedType is null) return false;
        var comparisons = new List<(string Property, BinaryOperator Operator, QVal Value)>();
        CollectWhereComparisons(where, startNode.Variable, runtime, parameters, comparisons);
        foreach (var (propertyName, op, value) in comparisons)
        {
            if (value.IsNull || value.Kind != QValueKind.Scalar) continue;
            if (!mappedType.Properties.ByName.TryGetValue(propertyName, out var propertyId)) continue;
            var property = mappedType.Properties.ById[propertyId];
            if (!property.Indexed) continue;
            if (op is not (BinaryOperator.Equal or BinaryOperator.LessThan or BinaryOperator.LessThanOrEqual
                or BinaryOperator.GreaterThan or BinaryOperator.GreaterThanOrEqual))
                continue;
            var hasLower = op is BinaryOperator.Equal or BinaryOperator.GreaterThan or BinaryOperator.GreaterThanOrEqual;
            var hasUpper = op is BinaryOperator.Equal or BinaryOperator.LessThan or BinaryOperator.LessThanOrEqual;
            var lowerInclusive = op is BinaryOperator.Equal or BinaryOperator.GreaterThanOrEqual;
            var upperInclusive = op is BinaryOperator.Equal or BinaryOperator.LessThanOrEqual;
            var tuple = new IndexTuple(value.Scalar);
            var matches = view.GetNodeIdsByIndex(mappedType.PrimaryLabelId, propertyId, hasLower, tuple, lowerInclusive, hasUpper, tuple, upperInclusive).Length;
            var kind = op == BinaryOperator.Equal ? "equality" : "range";
            var indexName = $"ix_{mappedType.Label}_{propertyName}";
            seek = new ExplainOperator("NodeIndexSeek", $"node type '{mappedType.Label}' property index '{indexName}' {kind}", indexName, matches);
            return true;
        }

        return false;
    }

    private static void CollectWhereComparisons(
        QExpr expression,
        string variable,
        ModelRuntime runtime,
        IReadOnlyDictionary<string, QVal> parameters,
        List<(string Property, BinaryOperator Operator, QVal Value)> comparisons)
    {
        if (expression is BinaryExpr { Operator: BinaryOperator.And } and)
        {
            CollectWhereComparisons(and.Left, variable, runtime, parameters, comparisons);
            CollectWhereComparisons(and.Right, variable, runtime, parameters, comparisons);
            return;
        }

        if (expression is not BinaryExpr binary) return;
        if (binary.Left is PropertyExpr { Target: VariableExpr owner } property && string.Equals(owner.Name, variable, StringComparison.Ordinal))
        {
            if (!TryEvaluateConstant(binary.Right, runtime, parameters, out var value)) return;
            comparisons.Add((property.Property, binary.Operator, value));
            return;
        }

        if (binary.Right is PropertyExpr { Target: VariableExpr otherOwner } otherProperty && string.Equals(otherOwner.Name, variable, StringComparison.Ordinal))
        {
            if (!TryEvaluateConstant(binary.Left, runtime, parameters, out var value)) return;
            var flipped = binary.Operator switch
            {
                BinaryOperator.LessThan => BinaryOperator.GreaterThan,
                BinaryOperator.LessThanOrEqual => BinaryOperator.GreaterThanOrEqual,
                BinaryOperator.GreaterThan => BinaryOperator.LessThan,
                BinaryOperator.GreaterThanOrEqual => BinaryOperator.LessThanOrEqual,
                _ => binary.Operator
            };
            comparisons.Add((otherProperty.Property, flipped, value));
        }
    }

    private static bool TryEvaluateConstant(QExpr expression, ModelRuntime runtime, IReadOnlyDictionary<string, QVal> parameters, out QVal value)
    {
        try
        {
            value = TextEvaluator.Evaluate(expression, new EvalScope(runtime, new RowContext(), parameters), CancellationToken.None);
            return true;
        }
        catch (QueryBindException)
        {
            value = QVal.Null;
            return false;
        }
    }

    private static ExplainOperator BuildAnchor(NodePattern pattern, GraphSnapshot view, ModelRuntime runtime, IReadOnlyDictionary<string, QVal> parameters, QueryExecutionOptions options)
    {
        NodeTypeRuntime? mappedType = null;
        string? labelName = null;
        foreach (var labelTest in pattern.Labels)
        {
            foreach (var alternative in labelTest.Alternatives)
            {
                labelName ??= alternative;
                if (runtime.TryGetLabelId(alternative, out var labelId) && mappedType is null)
                    mappedType = runtime.FindNodeTypeByPrimaryLabel(labelId);
            }
        }

        var emptyRow = new RowContext();
        var scope = new EvalScope(runtime, emptyRow, parameters);
        if (mappedType is not null)
        {
            var keyProperty = mappedType.KeyProperty;
            if (pattern.Properties.TryGetValue(keyProperty.Name, out var keyExpression))
            {
                try
                {
                    var key = TextEvaluator.Evaluate(keyExpression, scope, CancellationToken.None);
                    if (!key.IsNull && key.Kind == QValueKind.Scalar)
                    {
                        var count = view.TryGetNodeIdByKey(mappedType.PrimaryLabelId, key.Scalar, out _) ? 1 : 0;
                        return new ExplainOperator("NodeByKey", $"node type '{mappedType.Label}' by key '{keyProperty.Name}'", $"key:{mappedType.Label}:{keyProperty.Name}", count);
                    }
                }
                catch (QueryBindException)
                {
                    // Explain falls back to a scan when a map value cannot be evaluated before execution.
                }
            }

            foreach (var (name, expression) in pattern.Properties.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (!mappedType.Properties.ByName.TryGetValue(name, out var propertyId)) continue;
                var property = mappedType.Properties.ById[propertyId];
                if (!property.Indexed) continue;
                try
                {
                    var value = TextEvaluator.Evaluate(expression, scope, CancellationToken.None);
                    if (value.IsNull || value.Kind != QValueKind.Scalar) continue;
                    var matches = view.GetNodeIdsByIndex(mappedType.PrimaryLabelId, propertyId, true, new IndexTuple(value.Scalar), true, true, new IndexTuple(value.Scalar), true).Length;
                    return new ExplainOperator("NodeIndexSeek", $"node type '{mappedType.Label}' property index 'ix_{mappedType.Label}_{name}' equality", $"ix_{mappedType.Label}_{name}", matches);
                }
                catch (QueryBindException)
                {
                }
            }
        }

        if (labelName is not null && runtime.TryGetLabelId(labelName, out var resolvedLabel))
        {
            var nodes = view.GetNodesWithLabel(resolvedLabel);
            return new ExplainOperator("NodeLabelScan", labelName is null ? "any node" : $"node type '{labelName}'", $"label:{labelName}", nodes.Length);
        }

        return new ExplainOperator("NodeLabelScan", "all nodes", "nodes:all", view.NodeCount);
    }

    private static string RelationshipTypeDisplay(RelationshipPattern relationship)
    {
        if (relationship.Types.Count == 0) return "*";
        return string.Join(":", relationship.Types.Select(test => string.Join("|", test.Alternatives)));
    }

    private static ExplainOperator Wrap(string kind, string detail, string? indexName, long? estimatedRows, ExplainOperator? child)
        => new(kind, detail, indexName, estimatedRows, child is null ? null : [child]);

    private static bool ContainsAggregate(QExpr expression)
    {
        return expression switch
        {
            FunctionCallExpr call => call.Name.Equals("count", StringComparison.OrdinalIgnoreCase)
                || call.Name.Equals("sum", StringComparison.OrdinalIgnoreCase) || call.Name.Equals("avg", StringComparison.OrdinalIgnoreCase)
                || call.Name.Equals("min", StringComparison.OrdinalIgnoreCase) || call.Name.Equals("max", StringComparison.OrdinalIgnoreCase)
                || call.Name.Equals("collect", StringComparison.OrdinalIgnoreCase) || call.Arguments.Any(ContainsAggregate),
            BinaryExpr binary => ContainsAggregate(binary.Left) || ContainsAggregate(binary.Right),
            UnaryExpr unary => ContainsAggregate(unary.Operand),
            IsNullExpr isNull => ContainsAggregate(isNull.Operand),
            PropertyExpr property => ContainsAggregate(property.Target),
            IndexExpr index => ContainsAggregate(index.Target) || ContainsAggregate(index.Index),
            ListExpr list => list.Items.Any(ContainsAggregate),
            CaseExpr caseExpr => (caseExpr.Operand is not null && ContainsAggregate(caseExpr.Operand))
                || caseExpr.Branches.Any(branch => ContainsAggregate(branch.When) || ContainsAggregate(branch.Then))
                || (caseExpr.Else is not null && ContainsAggregate(caseExpr.Else)),
            _ => false
        };
    }

    private static string ExpressionShape(QExpr expression)
    {
        var builder = new StringBuilder();
        AppendExpressionShape(expression, builder);
        return builder.ToString();
    }

    private static void AppendExpressionShape(QExpr expression, StringBuilder builder)
    {
        switch (expression)
        {
            case LiteralExpr literal:
                builder.Append("lit:").Append(literal.Value switch
                {
                    null => "null",
                    bool => "bool",
                    long => "int",
                    double => "float",
                    string => "string",
                    _ => "value"
                });
                break;
            case ParameterExpr parameter:
                builder.Append('$').Append(parameter.Name);
                break;
            case VariableExpr variable:
                builder.Append(variable.Name);
                break;
            case PropertyExpr property:
                AppendExpressionShape(property.Target, builder);
                builder.Append('.').Append(property.Property);
                break;
            case IndexExpr index:
                AppendExpressionShape(index.Target, builder);
                builder.Append('[');
                AppendExpressionShape(index.Index, builder);
                builder.Append(']');
                break;
            case UnaryExpr unary:
                builder.Append(unary.Operator == UnaryOperator.Not ? "not(" : "neg(");
                AppendExpressionShape(unary.Operand, builder);
                builder.Append(')');
                break;
            case BinaryExpr binary:
                builder.Append(binary.Operator).Append('(');
                AppendExpressionShape(binary.Left, builder);
                builder.Append(',');
                AppendExpressionShape(binary.Right, builder);
                builder.Append(')');
                break;
            case IsNullExpr isNull:
                builder.Append(isNull.Negated ? "isNotNull(" : "isNull(");
                AppendExpressionShape(isNull.Operand, builder);
                builder.Append(')');
                break;
            case FunctionCallExpr call:
                builder.Append(call.Name.ToLowerInvariant()).Append('(');
                if (call.Distinct) builder.Append("distinct,");
                foreach (var argument in call.Arguments)
                {
                    AppendExpressionShape(argument, builder);
                    builder.Append(';');
                }

                builder.Append(')');
                break;
            case ListExpr list:
                builder.Append("list(");
                foreach (var item in list.Items)
                {
                    AppendExpressionShape(item, builder);
                    builder.Append(';');
                }

                builder.Append(')');
                break;
            case CaseExpr caseExpr:
                builder.Append("case(");
                if (caseExpr.Operand is not null) AppendExpressionShape(caseExpr.Operand, builder);
                foreach (var (when, then) in caseExpr.Branches)
                {
                    builder.Append("when(");
                    AppendExpressionShape(when, builder);
                    builder.Append(',');
                    AppendExpressionShape(then, builder);
                    builder.Append(')');
                }

                if (caseExpr.Else is not null) AppendExpressionShape(caseExpr.Else, builder);
                builder.Append(')');
                break;
            case StarExpr:
                builder.Append('*');
                break;
        }
    }

    private static string BuildCacheKey(QueryStatement statement, string modelFingerprint)
    {
        var builder = new StringBuilder();
        builder.Append("text;model=").Append(modelFingerprint).Append(';');
        foreach (var clause in statement.Clauses)
        {
            switch (clause)
            {
                case MatchClause match:
                    builder.Append("match:").Append(match.Optional ? "opt:" : string.Empty).Append(match.Search).Append(':').Append(match.DefaultMode).Append('[');
                    foreach (var pattern in match.Patterns)
                    {
                        if (pattern.PathVariable is not null) builder.Append(pattern.PathVariable).Append('=');
                        AppendNodeShape(pattern.Part.Start, builder);
                        foreach (var (relationship, node) in pattern.Part.Steps)
                        {
                            builder.Append(relationship.Direction).Append(':');
                            foreach (var type in relationship.Types) builder.Append(string.Join('|', type.Alternatives)).Append(':');
                            if (relationship.Quantifier is not null)
                                builder.Append('*').Append(relationship.Quantifier.Min).Append("..").Append(relationship.Quantifier.Max);
                            builder.Append(relationship.Mode).Append(':');
                            AppendNodeShape(node, builder);
                        }

                        builder.Append(',');
                    }

                    builder.Append("];");
                    if (match.Where is not null) builder.Append("where(").Append(ExpressionShape(match.Where)).Append(");");
                    break;
                case InsertClause insert:
                    builder.Append("insert:").Append(insert.Keyword).Append('[');
                    foreach (var pattern in insert.Patterns)
                    {
                        AppendNodeShape(pattern.Part.Start, builder);
                        foreach (var (relationship, node) in pattern.Part.Steps)
                        {
                            builder.Append(RelationshipTypeDisplay(relationship)).Append(':');
                            AppendNodeShape(node, builder);
                        }
                    }

                    builder.Append("];");
                    break;
                case SetClause set:
                    foreach (var item in set.Items)
                        builder.Append(item is SetPropertyItem propertyItem ? $"set:{propertyItem.Variable}.{propertyItem.Property};" : $"setlabel:{((SetLabelItem)item).Variable}:{((SetLabelItem)item).Label};");
                    break;
                case RemoveClause remove:
                    foreach (var item in remove.Items)
                        builder.Append(item is RemovePropertyItem propertyItem ? $"rem:{propertyItem.Variable}.{propertyItem.Property};" : $"remlabel:{((RemoveLabelItem)item).Variable}:{((RemoveLabelItem)item).Label};");
                    break;
                case DeleteClause delete:
                    builder.Append("delete:").Append(delete.Detach).Append(':').Append(string.Join(',', delete.Variables)).Append(';');
                    break;
                case ReturnClause ret:
                    builder.Append("return:").Append(ret.Distinct ? "distinct:" : string.Empty).Append(ret.Star ? "*" : string.Join(',', ret.Items.Select(item => ExpressionShape(item.Expression) + " as " + item.Alias))).Append(';');
                    builder.Append("group:").Append(string.Join(',', ret.GroupBy.Select(ExpressionShape))).Append(';');
                    builder.Append("order:").Append(string.Join(',', ret.OrderBy.Select(order => ExpressionShape(order.Expression) + (order.Descending ? "d" : "a") + (order.NullsFirst is null ? string.Empty : order.NullsFirst.Value ? "f" : "l")))).Append(';');
                    builder.Append("skip:").Append(ret.Skip is null ? "-" : ExpressionShape(ret.Skip)).Append(";limit:").Append(ret.Limit is null ? "-" : ExpressionShape(ret.Limit)).Append(';');
                    break;
            }
        }

        return builder.ToString();
    }

    private static void AppendNodeShape(NodePattern node, StringBuilder builder)
    {
        builder.Append('(').Append(node.Variable ?? string.Empty);
        foreach (var label in node.Labels) builder.Append(':').Append(string.Join('|', label.Alternatives));
        foreach (var property in node.Properties.Keys.OrderBy(name => name, StringComparer.Ordinal)) builder.Append('.').Append(property);
        builder.Append(')');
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
