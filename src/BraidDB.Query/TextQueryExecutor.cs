using System.Globalization;
using System.Text;
using BraidDB.Internal;
using BraidDB.Internal.Query;
using BraidDB.Model;
using BraidDB.Values;

namespace BraidDB.Query;

internal sealed class TextQueryExecutor
{
    private readonly ModelRuntime _runtime;
    private readonly ITextSession? _writer;
    private readonly GraphSnapshot _readSnapshot;
    private readonly QueryExecutionOptions _options;
    private readonly IReadOnlyDictionary<string, QVal> _parameters;
    private readonly CancellationToken _cancellationToken;
    private readonly QuerySummary _summary = new();

    private TextQueryExecutor(
        GraphSnapshot snapshot,
        ModelRuntime runtime,
        ITextSession? writer,
        QueryExecutionOptions options,
        IReadOnlyDictionary<string, QVal> parameters,
        CancellationToken cancellationToken)
    {
        _readSnapshot = snapshot;
        _runtime = runtime;
        _writer = writer;
        _options = options;
        _parameters = parameters;
        _cancellationToken = cancellationToken;
    }

    private GraphSnapshot View => _writer?.GetQuerySnapshot() ?? _readSnapshot;

    public static QueryResult Execute(
        QueryStatement statement,
        GraphSnapshot snapshot,
        ModelRuntime runtime,
        ITextSession? writer,
        QueryExecutionOptions options,
        IReadOnlyDictionary<string, QVal> parameters,
        CancellationToken cancellationToken)
    {
        Validate(statement, runtime, options, parameters, writer);
        var executor = new TextQueryExecutor(snapshot, runtime, writer, options, parameters, cancellationToken);
        return executor.Run(statement);
    }

    public static void Validate(
        QueryStatement statement,
        ModelRuntime runtime,
        QueryExecutionOptions options,
        IReadOnlyDictionary<string, QVal> parameters,
        ITextSession? writer = null)
    {
        if (statement.IsWrite && writer is { IsReadOnly: true })
            throw new UnsupportedFeatureException("BRAID-STOR-005", "The session is read-only; text write statements are not allowed.");
        options.Validate();
        foreach (var clause in statement.Clauses)
        {
            switch (clause)
            {
                case MatchClause match:
                    ValidatePatterns(match.Patterns, match.Search, options, runtime, parameters, validateLabels: true);
                    if (match.Where is not null) ValidateExpression(match.Where, parameters);
                    break;
                case InsertClause insert:
                    ValidatePatterns(insert.Patterns, PatternSearch.None, options, runtime, parameters, validateLabels: false);
                    break;
                case SetClause set:
                    foreach (var item in set.Items)
                    {
                        if (item is SetPropertyItem propertyItem) ValidateExpression(propertyItem.Value, parameters);
                    }

                    break;
                case RemoveClause:
                    break;
                case DeleteClause:
                    break;
                case ReturnClause ret:
                    foreach (var item in ret.Items) ValidateExpression(item.Expression, parameters);
                    foreach (var group in ret.GroupBy) ValidateExpression(group, parameters);
                    foreach (var order in ret.OrderBy) ValidateExpression(order.Expression, parameters);
                    if (ret.Skip is not null) ValidateExpression(ret.Skip, parameters);
                    if (ret.Limit is not null) ValidateExpression(ret.Limit, parameters);
                    break;
            }
        }
    }

    private static void ValidatePatterns(IReadOnlyList<GraphPattern> patterns, PatternSearch search, QueryExecutionOptions options, ModelRuntime runtime, IReadOnlyDictionary<string, QVal> parameters, bool validateLabels)
    {
        var hasQuantifier = false;
        foreach (var pattern in patterns)
        {
            ValidateNodePattern(pattern.Part.Start, options, runtime, parameters, validateLabels);
            foreach (var (relationship, node) in pattern.Part.Steps)
            {
                ValidateNodePattern(node, options, runtime, parameters, validateLabels);
                ValidateExpressionMap(relationship.Properties, parameters);
                if (relationship.Where is not null) ValidateExpression(relationship.Where, parameters);
                if (relationship.Quantifier is null) continue;
                hasQuantifier = true;
                var min = relationship.Quantifier.Min ?? 1;
                var max = relationship.Quantifier.Max;
                if (min < 0 || (max is not null && max < min))
                    throw new QueryBindException("BRAID-QUERY-130", $"Invalid quantifier bounds {min}..{(max is null ? "*" : max.Value.ToString(CultureInfo.InvariantCulture))}.");
                if (min > options.MaxExpansionDepth)
                    throw new QueryLimitException("BRAID-QUERY-020", $"Quantifier minimum {min} exceeds configured MaxExpansionDepth {options.MaxExpansionDepth}.");
                if (max is null && search == PatternSearch.None)
                    throw new QueryBindException("BRAID-QUERY-130", "Unbounded quantifiers require an ANY SHORTEST or ALL SHORTEST path search prefix.");
                if (max is not null && max > options.MaxExpansionDepth)
                    throw new QueryLimitException("BRAID-QUERY-020", $"Quantifier maximum {max} exceeds configured MaxExpansionDepth {options.MaxExpansionDepth}.");
                if (validateLabels && runtime.IsClosed)
                {
                    foreach (var typeTest in relationship.Types)
                    {
                        if (!typeTest.Alternatives.Any(type => runtime.RelationshipTypes.TryGetId(type, out _)))
                            throw new QueryBindException("BRAID-QUERY-131", $"Relationship type '{string.Join("|", typeTest.Alternatives)}' is not declared in the closed schema model.");
                    }
                }
            }
        }

        if (search != PatternSearch.None && !hasQuantifier)
            throw new QueryBindException("BRAID-QUERY-130", "A shortest path prefix requires at least one quantified relationship pattern.");
    }

    private static void ValidateNodePattern(NodePattern pattern, QueryExecutionOptions options, ModelRuntime runtime, IReadOnlyDictionary<string, QVal> parameters, bool validateLabels)
    {
        ValidateExpressionMap(pattern.Properties, parameters);
        if (pattern.Where is not null) ValidateExpression(pattern.Where, parameters);
        if (!validateLabels || !runtime.IsClosed) return;
        foreach (var labelTest in pattern.Labels)
        {
            if (!labelTest.Alternatives.Any(label => runtime.TryGetLabelId(label, out _)))
                throw new QueryBindException("BRAID-QUERY-131", $"Label '{string.Join("|", labelTest.Alternatives)}' is not declared in the closed schema model.");
        }
    }

    private static void ValidateExpressionMap(IReadOnlyDictionary<string, QExpr> map, IReadOnlyDictionary<string, QVal> parameters)
    {
        foreach (var value in map.Values) ValidateExpression(value, parameters);
    }

    private static void ValidateExpression(QExpr expression, IReadOnlyDictionary<string, QVal> parameters)
    {
        switch (expression)
        {
            case ParameterExpr parameter:
                if (!parameters.ContainsKey(parameter.Name))
                    throw new QueryBindException("BRAID-QUERY-110", $"Parameter '${parameter.Name}' was not supplied.");
                break;
            case PropertyExpr property:
                ValidateExpression(property.Target, parameters);
                break;
            case IndexExpr index:
                ValidateExpression(index.Target, parameters);
                ValidateExpression(index.Index, parameters);
                break;
            case UnaryExpr unary:
                ValidateExpression(unary.Operand, parameters);
                break;
            case BinaryExpr binary:
                ValidateExpression(binary.Left, parameters);
                ValidateExpression(binary.Right, parameters);
                break;
            case IsNullExpr isNull:
                ValidateExpression(isNull.Operand, parameters);
                break;
            case FunctionCallExpr call:
                foreach (var argument in call.Arguments) ValidateExpression(argument, parameters);
                break;
            case ListExpr list:
                foreach (var item in list.Items) ValidateExpression(item, parameters);
                break;
            case CaseExpr caseExpr:
                if (caseExpr.Operand is not null) ValidateExpression(caseExpr.Operand, parameters);
                foreach (var (when, then) in caseExpr.Branches)
                {
                    ValidateExpression(when, parameters);
                    ValidateExpression(then, parameters);
                }

                if (caseExpr.Else is not null) ValidateExpression(caseExpr.Else, parameters);
                break;
        }
    }

    private QueryResult Run(QueryStatement statement)
    {
        var rows = new List<RowContext> { new() };
        ReturnClause? returnClause = null;
        foreach (var clause in statement.Clauses)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            switch (clause)
            {
                case MatchClause match:
                    rows = ExecuteMatch(match, rows);
                    break;
                case InsertClause insert:
                    rows = ExecuteInsert(insert, rows);
                    break;
                case SetClause set:
                    ExecuteSet(set, rows);
                    break;
                case RemoveClause remove:
                    ExecuteRemove(remove, rows);
                    break;
                case DeleteClause delete:
                    ExecuteDelete(delete, rows);
                    break;
                case ReturnClause ret:
                    returnClause = ret;
                    break;
            }

        }

        if (returnClause is null)
            return new QueryResult([], [], _summary, statement.IsWrite);
        return ExecuteReturn(returnClause, rows, statement.IsWrite);
    }

    private void EnforceRowLimit(int count)
    {
        if (count > _options.MaxRows)
            throw new QueryLimitException("BRAID-QUERY-022", $"Result row count {count} exceeds configured MaxRows limit {_options.MaxRows}.");
    }

    private void EnforceIntermediateLimit(int count, string stage)
    {
        if (count > _options.MaxIntermediateRows)
            throw new QueryLimitException("BRAID-QUERY-022", $"{stage} row count {count} exceeds configured MaxIntermediateRows limit {_options.MaxIntermediateRows}.");
    }

    private List<RowContext> ExecuteMatch(MatchClause clause, List<RowContext> inputRows)
    {
        var result = new List<RowContext>();
        foreach (var baseRow in inputRows)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var current = new List<RowContext> { baseRow.Clone() };
            foreach (var pattern in clause.Patterns)
            {
                var next = new List<RowContext>();
                foreach (var row in current)
                {
                    foreach (var matched in MatchGraphPattern(pattern, clause, row))
                    {
                        _cancellationToken.ThrowIfCancellationRequested();
                        next.Add(matched);
                        EnforceIntermediateLimit(next.Count, "Pattern match");
                    }
                }

                current = next;
            }

            if (clause.Where is not null)
            {
                current = current.Where(row => TextEvaluator.PassesFilter(clause.Where, Scope(row), _cancellationToken)).ToList();
            }

            if (current.Count == 0 && clause.Optional)
            {
                var unmatched = baseRow.Clone();
                foreach (var variable in CollectPatternVariables(clause.Patterns))
                {
                    if (!unmatched.Contains(variable)) unmatched.Set(variable, QVal.Null);
                }

                result.Add(unmatched);
            }
            else
            {
                result.AddRange(current);
            }

            EnforceIntermediateLimit(result.Count, "Match clause");
        }

        return result;
    }

    private IEnumerable<RowContext> MatchGraphPattern(GraphPattern pattern, MatchClause clause, RowContext row)
    {
        var part = pattern.Part;
        foreach (var (startNode, startRow) in MatchStartNode(part.Start, row))
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var pathNodes = new List<NodeRecord> { startNode };
            var pathEdges = new List<RelationshipRecord>();
            foreach (var match in MatchSteps(pattern, clause, startRow, part, 0, startNode, pathNodes, pathEdges))
                yield return match;
        }
    }

    private IEnumerable<RowContext> MatchSteps(
        GraphPattern pattern,
        MatchClause clause,
        RowContext row,
        PatternPart part,
        int stepIndex,
        NodeRecord currentNode,
        List<NodeRecord> pathNodes,
        List<RelationshipRecord> pathEdges)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        if (stepIndex == part.Steps.Count)
        {
            if (pattern.PathVariable is not null)
            {
                var path = QVal.FromPath(new QueryPathData(pathNodes.ToArray(), pathEdges.ToArray()));
                if (row.TryGet(pattern.PathVariable, out var existing))
                {
                    if (existing.Kind != QValueKind.Path || existing.Path!.Edges.Length != path.Path!.Edges.Length
                        || !existing.Path.Edges.Select(edge => edge.Id).SequenceEqual(path.Path.Edges.Select(edge => edge.Id)))
                        yield break;
                    yield return row;
                    yield break;
                }

                var withPath = row.Clone();
                withPath.Set(pattern.PathVariable, path);
                yield return withPath;
                yield break;
            }

            yield return row;
            yield break;
        }

        var (relationship, nextNode) = part.Steps[stepIndex];
        if (relationship.Quantifier is null)
        {
            foreach (var (edge, neighbor, edgeRow) in EnumerateSingleEdges(relationship, currentNode, row))
            {
                if (!TryBindNode(nextNode, neighbor, edgeRow, out var nodeRow)) continue;
                pathNodes.Add(neighbor);
                pathEdges.Add(edge);
                foreach (var matched in MatchSteps(pattern, clause, nodeRow, part, stepIndex + 1, neighbor, pathNodes, pathEdges))
                    yield return matched;
                pathNodes.RemoveAt(pathNodes.Count - 1);
                pathEdges.RemoveAt(pathEdges.Count - 1);
            }

            yield break;
        }

        var segments = EnumerateVariablePaths(relationship, clause, currentNode, row).ToList();
        foreach (var segment in segments)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var segmentRow = row.Clone();
            if (relationship.Variable is not null)
            {
                var relList = QVal.FromList(segment.Edges.Select(QVal.FromRelationship).ToArray());
                if (segmentRow.Contains(relationship.Variable))
                {
                    var existing = segmentRow.Get(relationship.Variable);
                    if (existing.Kind != QValueKind.List || existing.AsList().Count != segment.Edges.Length
                        || !existing.AsList().Zip(segment.Edges, (value, edge) => value.Kind == QValueKind.Relationship && value.Relationship!.Id == edge.Id).All(equal => equal))
                        continue;
                }
                else
                {
                    segmentRow.Set(relationship.Variable, relList);
                }
            }

            var endNode = segment.Nodes[^1];
            if (!TryBindNode(nextNode, endNode, segmentRow, out var nodeRow)) continue;
            var addedNodes = segment.Nodes.Length - 1;
            pathNodes.AddRange(segment.Nodes.Skip(1));
            pathEdges.AddRange(segment.Edges);
            foreach (var matched in MatchSteps(pattern, clause, nodeRow, part, stepIndex + 1, endNode, pathNodes, pathEdges))
                yield return matched;
            pathNodes.RemoveRange(pathNodes.Count - addedNodes, addedNodes);
            pathEdges.RemoveRange(pathEdges.Count - segment.Edges.Length, segment.Edges.Length);
        }
    }

    private IEnumerable<(NodeRecord Node, RowContext Row)> MatchStartNode(NodePattern pattern, RowContext row)
    {
        if (pattern.Variable is not null && row.TryGet(pattern.Variable, out var bound))
        {
            if (bound.Kind != QValueKind.Node) yield break;
            if (NodeMatches(pattern, bound.Node!, row, out var boundRow)) yield return (bound.Node!, boundRow);
            yield break;
        }

        foreach (var node in CandidateNodes(pattern, row))
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (NodeMatches(pattern, node, row, out var matchedRow)) yield return (node, matchedRow);
        }
    }

    private IEnumerable<NodeRecord> CandidateNodes(NodePattern pattern, RowContext row)
    {
        var knownLabelIds = new List<int>();
        NodeTypeRuntime? mappedType = null;
        foreach (var labelTest in pattern.Labels)
        {
            var foundAny = false;
            foreach (var alternative in labelTest.Alternatives)
            {
                if (!_runtime.TryGetLabelId(alternative, out var labelId)) continue;
                foundAny = true;
                if (!knownLabelIds.Contains(labelId)) knownLabelIds.Add(labelId);
                mappedType ??= _runtime.FindNodeTypeByPrimaryLabel(labelId);
            }

            if (!foundAny) return [];
        }

        var propertyValues = new Dictionary<string, QVal>(StringComparer.Ordinal);
        var scope = Scope(row);
        foreach (var (name, expression) in pattern.Properties)
            propertyValues[name] = TextEvaluator.Evaluate(expression, scope, _cancellationToken);

        if (mappedType is not null)
        {
            var keyProperty = mappedType.KeyProperty;
            if (propertyValues.TryGetValue(keyProperty.Name, out var keyValue) && !keyValue.IsNull
                && keyValue.Kind == QValueKind.Scalar
                && View.TryGetNodeIdByKey(mappedType.PrimaryLabelId, keyValue.Scalar, out var keyedId)
                && View.TryGetNode(keyedId, out var keyedNode))
            {
                return [keyedNode];
            }

            if (propertyValues.TryGetValue(keyProperty.Name, out var missingKey) && !missingKey.IsNull && missingKey.Kind == QValueKind.Scalar)
                return [];

            var indexedCandidates = new List<NodeId>();
            foreach (var (name, value) in propertyValues)
            {
                if (value.IsNull || value.Kind != QValueKind.Scalar) continue;
                if (!mappedType.Properties.ByName.TryGetValue(name, out var propertyId)) continue;
                var property = mappedType.Properties.ById[propertyId];
                if (!property.Indexed) continue;
                var ids = View.GetNodeIdsByIndex(mappedType.PrimaryLabelId, propertyId, true, new IndexTuple(value.Scalar), true, true, new IndexTuple(value.Scalar), true);
                if (indexedCandidates.Count == 0) indexedCandidates.AddRange(ids);
                else indexedCandidates = indexedCandidates.Intersect(ids).ToList();
            }

            if (propertyValues.Count > 0 && indexedCandidates.Count > 0)
            {
                return indexedCandidates.Select(id => View.TryGetNode(id, out var node) ? node : null).Where(node => node is not null).Select(node => node!).ToArray();
            }
        }

        if (knownLabelIds.Count > 0)
        {
            var ids = new HashSet<NodeId>();
            foreach (var labelId in knownLabelIds)
            {
                foreach (var node in View.GetNodesWithLabel(labelId)) ids.Add(node.Id);
            }

            return ids.OrderBy(id => id.Value).Select(id => View.TryGetNode(id, out var node) ? node! : throw new InvalidOperationException()).ToArray();
        }

        return View.GetAllNodes();
    }

    private bool NodeMatches(NodePattern pattern, NodeRecord node, RowContext row, out RowContext matchedRow)
    {
        matchedRow = row;
        foreach (var labelTest in pattern.Labels)
        {
            var matched = false;
            foreach (var alternative in labelTest.Alternatives)
            {
                if (_runtime.TryGetLabelId(alternative, out var labelId) && node.HasLabel(labelId))
                {
                    matched = true;
                    break;
                }
            }

            if (!matched) return false;
        }

        if (pattern.Variable is not null && row.TryGet(pattern.Variable, out var existing))
        {
            if (existing.Kind != QValueKind.Node || existing.Node!.Id != node.Id) return false;
        }

        var candidateRow = row.Clone();
        if (pattern.Variable is not null) candidateRow.Set(pattern.Variable, QVal.FromNode(node));
        if (!MapMatchesNode(node, pattern.Properties, candidateRow, out var mappedRow)) return false;
        candidateRow = mappedRow;
        if (pattern.Where is not null && !TextEvaluator.PassesFilter(pattern.Where, Scope(candidateRow), _cancellationToken)) return false;
        matchedRow = candidateRow;
        return true;
    }

    private bool TryBindNode(NodePattern pattern, NodeRecord node, RowContext row, out RowContext boundRow)
        => NodeMatches(pattern, node, row, out boundRow);

    private bool MapMatchesNode(NodeRecord node, IReadOnlyDictionary<string, QExpr> map, RowContext row, out RowContext matchedRow)
    {
        matchedRow = row;
        if (map.Count == 0) return true;
        var type = _runtime.FindNodeTypeByPrimaryLabel(node.PrimaryLabelId);
        var scope = Scope(row);
        foreach (var (name, expression) in map)
        {
            var expected = TextEvaluator.Evaluate(expression, scope, _cancellationToken);
            int propertyId;
            if (type is not null && type.Properties.ByName.TryGetValue(name, out var typedId)) propertyId = typedId;
            else if (!_runtime.TryGetPropertyId(name, out propertyId)) return false;
            var found = node.TryGetProperty(propertyId, out var actual);
            if (expected.IsNull)
            {
                if (found) return false;
                continue;
            }

            if (!found || expected.Kind != QValueKind.Scalar || !actual.Equals(expected.Scalar)) return false;
        }

        return true;
    }

    private bool MapMatchesRelationship(RelationshipRecord edge, IReadOnlyDictionary<string, QExpr> map, RowContext row)
    {
        if (map.Count == 0) return true;
        var type = _runtime.FindRelationshipTypeByTypeId(edge.TypeId);
        var scope = Scope(row);
        foreach (var (name, expression) in map)
        {
            var expected = TextEvaluator.Evaluate(expression, scope, _cancellationToken);
            int propertyId;
            if (type is not null && type.Properties.ByName.TryGetValue(name, out var typedId)) propertyId = typedId;
            else if (!_runtime.TryGetPropertyId(name, out propertyId)) return false;
            var found = edge.TryGetProperty(propertyId, out var actual);
            if (expected.IsNull)
            {
                if (found) return false;
                continue;
            }

            if (!found || expected.Kind != QValueKind.Scalar || !actual.Equals(expected.Scalar)) return false;
        }

        return true;
    }

    private IEnumerable<(RelationshipRecord Edge, NodeRecord Neighbor, RowContext Row)> EnumerateSingleEdges(RelationshipPattern pattern, NodeRecord current, RowContext row)
    {
        var typeFilter = ResolveSingleTypeFilter(pattern);
        var edgeIds = pattern.Direction switch
        {
            PatternDirection.Out => View.GetOutgoing(current.Id, typeFilter),
            PatternDirection.In => View.GetIncoming(current.Id, typeFilter),
            _ => View.GetIncident(current.Id, typeFilter)
        };

        foreach (var edgeId in edgeIds)
        {
            if (!View.TryGetRelationship(edgeId, out var edge)) continue;
            if (!EdgeMatchesPattern(pattern, edge, row, out var edgeRow)) continue;
            var neighborId = pattern.Direction switch
            {
                PatternDirection.Out => edge.Target,
                PatternDirection.In => edge.Source,
                _ => edge.Source == current.Id ? edge.Target : edge.Source
            };
            if (!View.TryGetNode(neighborId, out var neighbor)) continue;
            yield return (edge, neighbor, edgeRow);
        }
    }

    private int? ResolveSingleTypeFilter(RelationshipPattern pattern)
    {
        if (pattern.Types.Count != 1 || pattern.Types[0].Alternatives.Count != 1) return null;
        return _runtime.RelationshipTypes.TryGetId(pattern.Types[0].Alternatives[0], out var id) ? id : null;
    }

    private bool EdgeMatchesPattern(RelationshipPattern pattern, RelationshipRecord edge, RowContext row, out RowContext matchedRow)
    {
        matchedRow = row;
        foreach (var typeTest in pattern.Types)
        {
            var typeName = _runtime.GetRelationshipTypeName(edge.TypeId);
            if (!typeTest.Alternatives.Any(alternative => string.Equals(alternative, typeName, StringComparison.Ordinal))) return false;
        }

        if (pattern.Variable is not null && row.TryGet(pattern.Variable, out var existing) && pattern.Quantifier is null)
        {
            if (existing.Kind != QValueKind.Relationship || existing.Relationship!.Id != edge.Id) return false;
        }

        var candidateRow = row.Clone();
        if (pattern.Variable is not null) candidateRow.Set(pattern.Variable, QVal.FromRelationship(edge));
        if (!MapMatchesRelationship(edge, pattern.Properties, candidateRow)) return false;
        if (pattern.Where is not null && !TextEvaluator.PassesFilter(pattern.Where, Scope(candidateRow), _cancellationToken)) return false;
        matchedRow = candidateRow;
        return true;
    }

    private IEnumerable<PathSegment> EnumerateVariablePaths(RelationshipPattern pattern, MatchClause clause, NodeRecord start, RowContext row)
    {
        var quantifier = pattern.Quantifier!;
        var min = quantifier.Min ?? 1;
        var max = quantifier.Max ?? _options.MaxExpansionDepth;
        if (min < 0 || max < min) throw new QueryBindException("BRAID-QUERY-130", $"Invalid quantifier bounds {min}..{max}.");
        if (max > _options.MaxExpansionDepth)
            throw new QueryLimitException("BRAID-QUERY-020", $"Quantifier maximum {max} exceeds configured MaxExpansionDepth {_options.MaxExpansionDepth}.");
        if (quantifier.Max is null && clause.Search == PatternSearch.None)
            throw new QueryBindException("BRAID-QUERY-130", "Unbounded quantifiers require an ANY SHORTEST or ALL SHORTEST path search prefix.");
        var mode = pattern.Mode ?? clause.DefaultMode;
        return clause.Search == PatternSearch.None
            ? EnumerateBoundedPaths(pattern, start, row, mode, min, max)
            : EnumerateShortestPaths(pattern, start, row, mode, min, max, clause.Search);
    }

    private IEnumerable<PathSegment> EnumerateBoundedPaths(RelationshipPattern pattern, NodeRecord start, RowContext row, PathMode mode, int min, int max)
    {
        var results = new List<PathSegment>();
        var budget = new[] { 0 };
        var nodes = new List<NodeRecord> { start };
        var edges = new List<RelationshipRecord>();
        var used = new HashSet<RelationshipId>();
        Walk(current: start, depth: 0, nodes, edges, used, results, pattern, row, mode, min, max, budget);
        return results;
    }

    private void Walk(
        NodeRecord current,
        int depth,
        List<NodeRecord> nodes,
        List<RelationshipRecord> edges,
        HashSet<RelationshipId> used,
        List<PathSegment> results,
        RelationshipPattern pattern,
        RowContext row,
        PathMode mode,
        int min,
        int max,
        int[] budget)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        if (depth >= min) results.Add(new PathSegment(edges.ToArray(), nodes.ToArray()));
        if (depth >= max) return;
        foreach (var (edge, neighbor, _) in EnumerateSingleEdges(pattern, current, row))
        {
            if (++budget[0] > Math.Max(100_000, _options.MaxRows * 16))
                throw new QueryLimitException("BRAID-QUERY-022", "Variable-length path expansion exceeded the configured work budget.");
            if (mode == PathMode.Trail && !used.Add(edge.Id)) continue;
            nodes.Add(neighbor);
            edges.Add(edge);
            Walk(neighbor, depth + 1, nodes, edges, used, results, pattern, row, mode, min, max, budget);
            edges.RemoveAt(edges.Count - 1);
            nodes.RemoveAt(nodes.Count - 1);
            if (mode == PathMode.Trail) used.Remove(edge.Id);
            EnforceIntermediateLimit(results.Count, "Variable-length path expansion");
        }
    }

    private IEnumerable<PathSegment> EnumerateShortestPaths(RelationshipPattern pattern, NodeRecord start, RowContext row, PathMode mode, int min, int max, PatternSearch search)
    {
        var results = new List<PathSegment>();
        var visitedDistance = new Dictionary<NodeId, int> { [start.Id] = 0 };
        var frontier = new List<PathState> { new(start, [], [start], new HashSet<RelationshipId>()) };
        var cap = Math.Max(1, _options.MaxPathResults);
        for (var depth = 1; depth <= max && frontier.Count > 0; depth++)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var next = new List<PathState>();
            foreach (var state in frontier)
            {
                foreach (var (edge, neighbor, _) in EnumerateSingleEdges(pattern, state.Current, row))
                {
                    if (mode == PathMode.Trail && state.Used.Contains(edge.Id)) continue;
                    if (visitedDistance.TryGetValue(neighbor.Id, out var existing))
                    {
                        if (existing < depth) continue;
                        if (search == PatternSearch.AnyShortest && existing == depth) continue;
                    }
                    var used = new HashSet<RelationshipId>(state.Used);
                    if (mode == PathMode.Trail) used.Add(edge.Id);
                    var nodes = new List<NodeRecord>(state.Nodes) { neighbor };
                    var edges = new List<RelationshipRecord>(state.Edges) { edge };
                    next.Add(new PathState(neighbor, edges, nodes, used));
                    if (next.Count > Math.Min(int.MaxValue, cap * 32L))
                        throw new QueryLimitException("BRAID-QUERY-022", $"Shortest path frontier exceeded the configured result cap ({cap}).");
                }
            }

            var seenThisLayer = new HashSet<NodeId>();
            if (search == PatternSearch.AnyShortest)
            {
                foreach (var state in next)
                {
                    if (!seenThisLayer.Add(state.Current.Id)) continue;
                    visitedDistance[state.Current.Id] = depth;
                }
            }
            else
            {
                foreach (var state in next)
                {
                    if (!visitedDistance.ContainsKey(state.Current.Id)) visitedDistance[state.Current.Id] = depth;
                }
            }

            var shortestThisDepth = new List<PathState>();
            var anySeenThisLayer = new HashSet<NodeId>(seenThisLayer);
            foreach (var state in next)
            {
                if (!visitedDistance.TryGetValue(state.Current.Id, out var dist) || dist != depth) continue;
                if (search == PatternSearch.AnyShortest)
                {
                    if (!anySeenThisLayer.Remove(state.Current.Id)) continue;
                    shortestThisDepth.Add(state);
                }
                else
                {
                    shortestThisDepth.Add(state);
                }
            }

            if (depth >= min)
            {
                foreach (var state in shortestThisDepth)
                {
                    results.Add(new PathSegment(state.Edges.ToArray(), state.Nodes.ToArray()));
                    if (results.Count > cap)
                        throw new QueryLimitException("BRAID-QUERY-022", $"Shortest path result count exceeds configured cap {cap}.");
                }
            }

            frontier = next;
        }

        return results;
    }

    private sealed record PathSegment(RelationshipRecord[] Edges, NodeRecord[] Nodes);
    private sealed record PathState(NodeRecord Current, IReadOnlyList<RelationshipRecord> Edges, IReadOnlyList<NodeRecord> Nodes, HashSet<RelationshipId> Used);

    private List<RowContext> ExecuteInsert(InsertClause clause, List<RowContext> rows)
    {
        if (_writer is null) throw new UnsupportedFeatureException("BRAID-STOR-005", "Text write statements require a writable session.");
        var working = rows;
        foreach (var pattern in clause.Patterns)
        {
            var next = new List<RowContext>();
            foreach (var row in working)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                var currentRow = row.Clone();
                var current = CreateOrBindNode(pattern.Part.Start, currentRow);
                foreach (var (relationship, node) in pattern.Part.Steps)
                {
                    var right = CreateOrBindNode(node, currentRow);
                    if (relationship.Direction == PatternDirection.Both)
                        throw new QueryBindException("BRAID-QUERY-132", "INSERT/CREATE relationships must be directed.");
                    if (relationship.Quantifier is not null || relationship.Where is not null)
                        throw new QueryBindException("BRAID-QUERY-132", "INSERT/CREATE relationships cannot use quantifiers or WHERE predicates.");
                    var typeName = ResolveCreateType(relationship);
                    var properties = EvaluateCreateProperties(relationship.Properties, currentRow);
                    var sourceId = relationship.Direction == PatternDirection.Out ? current.Id : right.Id;
                    var targetId = relationship.Direction == PatternDirection.Out ? right.Id : current.Id;
                    var relationshipId = _writer.CreateTextRelationship(typeName, sourceId, targetId, properties);
                    _summary.RelationshipsCreated++;
                    if (!View.TryGetRelationship(relationshipId, out var createdRelationship))
                        throw new InvalidOperationException("Created relationship is missing from the write draft.");
                    if (relationship.Variable is not null) currentRow.Set(relationship.Variable, QVal.FromRelationship(createdRelationship));
                    current = right;
                }

                if (pattern.PathVariable is not null)
                    throw new QueryBindException("BRAID-QUERY-132", "Path variables are not supported in INSERT/CREATE patterns.");
                next.Add(currentRow);
            }

            working = next;
        }

        return working;
    }

    private NodeRecord CreateOrBindNode(NodePattern pattern, RowContext row)
    {
        if (pattern.Variable is not null && row.TryGet(pattern.Variable, out var existing))
        {
            if (existing.Kind != QValueKind.Node)
                throw new QueryBindException("BRAID-QUERY-132", $"Variable '{pattern.Variable}' is already bound to a non-node value.");
            return existing.Node!;
        }

        if (pattern.Where is not null)
            throw new QueryBindException("BRAID-QUERY-132", "Inline WHERE predicates are not supported on INSERT/CREATE nodes.");
        var labels = new List<string>();
        foreach (var labelTest in pattern.Labels)
        {
            if (labelTest.Alternatives.Count != 1)
                throw new QueryBindException("BRAID-QUERY-132", "INSERT/CREATE node labels must be single labels, not label disjunctions.");
            labels.Add(labelTest.Alternatives[0]);
        }

        var properties = EvaluateCreateProperties(pattern.Properties, row);
        var nodeId = _writer!.CreateTextNode(labels.ToArray(), properties);
        _summary.NodesCreated++;
        if (!View.TryGetNode(nodeId, out var created))
            throw new InvalidOperationException("Created node is missing from the write draft.");
        if (pattern.Variable is not null) row.Set(pattern.Variable, QVal.FromNode(created));
        return created;
    }

    private string ResolveCreateType(RelationshipPattern pattern)
    {
        if (pattern.Types.Count != 1 || pattern.Types[0].Alternatives.Count != 1)
            throw new QueryBindException("BRAID-QUERY-132", "INSERT/CREATE relationships require exactly one relationship type.");
        return pattern.Types[0].Alternatives[0];
    }

    private Dictionary<string, GraphValue> EvaluateCreateProperties(IReadOnlyDictionary<string, QExpr> properties, RowContext row)
    {
        var result = new Dictionary<string, GraphValue>(StringComparer.Ordinal);
        var scope = Scope(row);
        foreach (var (name, expression) in properties)
        {
            var value = TextEvaluator.Evaluate(expression, scope, _cancellationToken);
            if (value.IsNull) continue;
            if (value.Kind != QValueKind.Scalar)
                throw new QueryBindException("BRAID-QUERY-132", $"Create property '{name}' must be a scalar value.");
            result[name] = value.Scalar;
        }

        return result;
    }

    private void ExecuteSet(SetClause clause, List<RowContext> rows)
    {
        if (_writer is null) throw new UnsupportedFeatureException("BRAID-STOR-005", "Text write statements require a writable session.");
        foreach (var row in rows)
        {
            foreach (var item in clause.Items)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                switch (item)
                {
                    case SetPropertyItem propertyItem:
                        var target = row.Get(propertyItem.Variable);
                        if (target.IsNull) continue;
                        var value = TextEvaluator.Evaluate(propertyItem.Value, Scope(row), _cancellationToken);
                        if (target.Kind == QValueKind.Node)
                        {
                            if (value.IsNull) _writer.RemoveTextNodeProperty(target.Node!.Id, propertyItem.Property);
                            else _writer.SetTextNodeProperty(target.Node!.Id, propertyItem.Property, RequireScalar(value, propertyItem.Property));
                            RefreshNode(row, propertyItem.Variable, target.Node!.Id);
                            _summary.PropertiesSet++;
                        }
                        else if (target.Kind == QValueKind.Relationship)
                        {
                            if (value.IsNull) _writer.RemoveTextRelationshipProperty(target.Relationship!.Id, propertyItem.Property);
                            else _writer.SetTextRelationshipProperty(target.Relationship!.Id, propertyItem.Property, RequireScalar(value, propertyItem.Property));
                            RefreshRelationship(row, propertyItem.Variable, target.Relationship!.Id);
                            _summary.PropertiesSet++;
                        }
                        else
                        {
                            throw new QueryBindException("BRAID-QUERY-132", "SET property requires a node or relationship variable.");
                        }

                        break;
                    case SetLabelItem labelItem:
                        var labelTarget = row.Get(labelItem.Variable);
                        if (labelTarget.IsNull) continue;
                        if (labelTarget.Kind != QValueKind.Node) throw new QueryBindException("BRAID-QUERY-132", "SET label requires a node variable.");
                        _writer.AddTextLabel(labelTarget.Node!.Id, labelItem.Label);
                        RefreshNode(row, labelItem.Variable, labelTarget.Node.Id);
                        _summary.LabelsAdded++;
                        break;
                }
            }
        }
    }

    private void ExecuteRemove(RemoveClause clause, List<RowContext> rows)
    {
        if (_writer is null) throw new UnsupportedFeatureException("BRAID-STOR-005", "Text write statements require a writable session.");
        foreach (var row in rows)
        {
            foreach (var item in clause.Items)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                switch (item)
                {
                    case RemovePropertyItem propertyItem:
                        var target = row.Get(propertyItem.Variable);
                        if (target.IsNull) continue;
                        if (target.Kind == QValueKind.Node)
                        {
                            _writer.RemoveTextNodeProperty(target.Node!.Id, propertyItem.Property);
                            RefreshNode(row, propertyItem.Variable, target.Node.Id);
                            _summary.PropertiesRemoved++;
                        }
                        else if (target.Kind == QValueKind.Relationship)
                        {
                            _writer.RemoveTextRelationshipProperty(target.Relationship!.Id, propertyItem.Property);
                            RefreshRelationship(row, propertyItem.Variable, target.Relationship.Id);
                            _summary.PropertiesRemoved++;
                        }
                        else
                        {
                            throw new QueryBindException("BRAID-QUERY-132", "REMOVE property requires a node or relationship variable.");
                        }

                        break;
                    case RemoveLabelItem labelItem:
                        var labelTarget = row.Get(labelItem.Variable);
                        if (labelTarget.IsNull) continue;
                        if (labelTarget.Kind != QValueKind.Node) throw new QueryBindException("BRAID-QUERY-132", "REMOVE label requires a node variable.");
                        _writer.RemoveTextLabel(labelTarget.Node!.Id, labelItem.Label);
                        RefreshNode(row, labelItem.Variable, labelTarget.Node.Id);
                        _summary.LabelsRemoved++;
                        break;
                }
            }
        }
    }

    private void ExecuteDelete(DeleteClause clause, List<RowContext> rows)
    {
        if (_writer is null) throw new UnsupportedFeatureException("BRAID-STOR-005", "Text write statements require a writable session.");
        foreach (var row in rows)
        {
            foreach (var variable in clause.Variables)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                var target = row.Get(variable);
                if (target.IsNull) continue;
                if (target.Kind == QValueKind.Node)
                {
                    if (!View.TryGetNode(target.Node!.Id, out _)) continue;
                    var incident = View.GetIncident(target.Node.Id);
                    if (incident.Length > 0 && !clause.Detach)
                        throw new ConstraintViolationException("BRAID-CONSTRAINT-005", "Cannot delete node because it still has incident relationships; use DETACH DELETE or delete the relationships first.");
                    if (clause.Detach) _summary.RelationshipsDeleted += incident.Length;
                    _writer.DeleteTextNode(target.Node.Id, clause.Detach);
                    _summary.NodesDeleted++;
                }
                else if (target.Kind == QValueKind.Relationship)
                {
                    if (!View.TryGetRelationship(target.Relationship!.Id, out _)) continue;
                    _writer.DeleteTextRelationship(target.Relationship.Id);
                    _summary.RelationshipsDeleted++;
                }
                else
                {
                    throw new QueryBindException("BRAID-QUERY-132", "DELETE requires node or relationship variables.");
                }
            }
        }
    }

    private void RefreshNode(RowContext row, string variable, NodeId nodeId)
    {
        if (View.TryGetNode(nodeId, out var refreshed)) row.Set(variable, QVal.FromNode(refreshed));
    }

    private void RefreshRelationship(RowContext row, string variable, RelationshipId relationshipId)
    {
        if (View.TryGetRelationship(relationshipId, out var refreshed)) row.Set(variable, QVal.FromRelationship(refreshed));
    }

    private static GraphValue RequireScalar(QVal value, string property)
    {
        if (value.Kind != QValueKind.Scalar)
            throw new QueryBindException("BRAID-QUERY-132", $"SET property '{property}' requires a scalar value.");
        return value.Scalar;
    }

    private QueryResult ExecuteReturn(ReturnClause clause, List<RowContext> rows, bool isWrite)
    {
        var items = BuildReturnItems(clause, rows);
        var columns = items.Select(item => item.Alias).ToArray();
        if (columns.Distinct(StringComparer.Ordinal).Count() != columns.Length)
            throw new QueryBindException("BRAID-QUERY-124", "RETURN aliases must be unique.");
        var hasAggregate = items.Any(item => TextEvaluator.ContainsAggregate(item.Expression));
        var groupByExpressions = clause.GroupBy.Count > 0
            ? clause.GroupBy.ToArray()
            : hasAggregate
                ? items.Where(item => !TextEvaluator.ContainsAggregate(item.Expression)).Select(item => item.Expression).ToArray()
                : [];
        var grouped = clause.GroupBy.Count > 0 || hasAggregate;

        var projected = new List<ProjectedRow>();
        if (grouped)
        {
            var groups = new List<GroupBucket>();
            foreach (var row in rows)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                var scope = Scope(row);
                var keyValues = groupByExpressions.Select(expression => TextEvaluator.Evaluate(expression, scope, _cancellationToken)).ToArray();
                var keyText = BuildGroupKey(keyValues);
                var bucket = groups.FirstOrDefault(candidate => candidate.Key == keyText);
                if (bucket is null)
                {
                    bucket = new GroupBucket(keyText, keyValues, row);
                    groups.Add(bucket);
                }

                bucket.Rows.Add(row);
            }

            if (rows.Count == 0 && groupByExpressions.Length == 0) groups.Add(new GroupBucket(string.Empty, [], new RowContext()));
            foreach (var bucket in groups)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                var scope = new EvalScope(_runtime, bucket.RepresentativeRow, _parameters, bucket.Rows);
                var values = new Dictionary<string, QVal>(StringComparer.Ordinal);
                for (var i = 0; i < items.Count; i++)
                    values[items[i].Alias] = TextEvaluator.Evaluate(items[i].Expression, scope, _cancellationToken);
                projected.Add(new ProjectedRow(bucket.RepresentativeRow, bucket.Rows, values, projected.Count, bucket.KeyValues));
            }
        }
        else
        {
            foreach (var row in rows)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                var scope = Scope(row);
                var values = new Dictionary<string, QVal>(StringComparer.Ordinal);
                foreach (var item in items)
                    values[item.Alias] = TextEvaluator.Evaluate(item.Expression, scope, _cancellationToken);
                projected.Add(new ProjectedRow(row, null, values, projected.Count, []));
            }
        }

        if (clause.Distinct)
        {
            var unique = new List<ProjectedRow>();
            foreach (var row in projected)
            {
                if (unique.Any(existing => RowValuesEqual(existing.Values, row.Values))) continue;
                unique.Add(row);
            }

            projected = unique;
        }

        if (clause.OrderBy.Count > 0)
        {
            projected.Sort((left, right) =>
            {
                foreach (var order in clause.OrderBy)
                {
                    var leftValue = EvaluateOrderExpression(order.Expression, left, items);
                    var rightValue = EvaluateOrderExpression(order.Expression, right, items);
                    var comparison = CompareOrderValues(leftValue, rightValue, order, left, right);
                    if (comparison != 0) return comparison;
                }

                return left.Index.CompareTo(right.Index);
            });
        }

        var skip = clause.Skip is null ? 0 : EvaluateCount(clause.Skip, "OFFSET/SKIP");
        var limit = clause.Limit is null ? int.MaxValue : EvaluateCount(clause.Limit, "LIMIT");
        IEnumerable<ProjectedRow> selected = projected;
        if (skip > 0) selected = selected.Skip(skip);
        if (limit != int.MaxValue) selected = selected.Take(limit);
        var materialized = selected.ToList();
        EnforceRowLimit(materialized.Count);
        var resultRows = new List<GraphRow>(materialized.Count);
        var rawRows = new List<IReadOnlyDictionary<string, QVal>>(materialized.Count);
        foreach (var projectedRow in materialized)
        {
            var publicValues = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var column in columns)
                publicValues[column] = TextValues.ToPublic(projectedRow.Values[column], _runtime);
            resultRows.Add(new GraphRow(columns, publicValues));
            rawRows.Add(projectedRow.Values);
        }

        return new QueryResult(columns, resultRows, _summary, isWrite, rawRows);
    }

    private List<ReturnItem> BuildReturnItems(ReturnClause clause, List<RowContext> rows)
    {
        if (!clause.Star) return clause.Items.ToList();
        var names = new List<string>();
        foreach (var row in rows)
        {
            foreach (var name in row.Order)
            {
                if (!names.Contains(name, StringComparer.Ordinal)) names.Add(name);
            }
        }

        return names.Select(name => new ReturnItem(new VariableExpr(default, name), name, name)).ToList();
    }

    private QVal EvaluateOrderExpression(QExpr expression, ProjectedRow row, IReadOnlyList<ReturnItem> items)
    {
        if (expression is VariableExpr variable && row.Values.TryGetValue(variable.Name, out var aliasValue)) return aliasValue;
        if (expression is LiteralExpr { Value: long index } && index >= 1 && index <= items.Count)
            return row.Values[items[(int)index - 1].Alias];
        var scope = new EvalScope(_runtime, row.Row, _parameters, row.Group);
        return TextEvaluator.Evaluate(expression, scope, _cancellationToken);
    }

    private static int CompareOrderValues(QVal left, QVal right, OrderItem order, ProjectedRow leftRow, ProjectedRow rightRow)
    {
        if (left.IsNull || right.IsNull)
        {
            if (left.IsNull && right.IsNull) return 0;
            var nullFirst = order.NullsFirst ?? !order.Descending;
            return left.IsNull ? (nullFirst ? -1 : 1) : (nullFirst ? 1 : -1);
        }

        int comparison;
        if (left.Kind == QValueKind.Scalar && right.Kind == QValueKind.Scalar)
            comparison = left.Scalar.CompareTo(right.Scalar);
        else if (left.Kind == QValueKind.Node && right.Kind == QValueKind.Node)
            comparison = left.Node!.Id.Value.CompareTo(right.Node!.Id.Value);
        else if (left.Kind == QValueKind.Relationship && right.Kind == QValueKind.Relationship)
            comparison = left.Relationship!.Id.Value.CompareTo(right.Relationship!.Id.Value);
        else
            comparison = leftRow.Index.CompareTo(rightRow.Index);
        return order.Descending ? -comparison : comparison;
    }

    private bool RowValuesEqual(IReadOnlyDictionary<string, QVal> left, IReadOnlyDictionary<string, QVal> right)
    {
        foreach (var (key, value) in left)
        {
            if (!right.TryGetValue(key, out var other)) return false;
            if (value.IsNull != other.IsNull) return false;
            if (value.IsNull) continue;
            if (!TextEvaluator.ValuesEqualForGrouping(value, other, _runtime)) return false;
        }

        return true;
    }

    private string BuildGroupKey(IReadOnlyList<QVal> values)
    {
        if (values.Count == 0) return string.Empty;
        var builder = new StringBuilder();
        foreach (var value in values)
        {
            builder.Append(value.Kind).Append(':');
            switch (value.Kind)
            {
                case QValueKind.Null:
                    builder.Append("null");
                    break;
                case QValueKind.Scalar:
                    builder.Append(value.Scalar.Kind).Append(':').Append(value.Scalar.ToString());
                    break;
                case QValueKind.Node:
                    builder.Append(value.Node!.Id.Value);
                    break;
                case QValueKind.Relationship:
                    builder.Append(value.Relationship!.Id.Value);
                    break;
                default:
                    builder.Append(TextValues.ToPublic(value, _runtime)?.ToString() ?? string.Empty);
                    break;
            }

            builder.Append('|');
        }

        return builder.ToString();
    }

    private int EvaluateCount(QExpr expression, string clauseName)
    {
        var value = TextEvaluator.Evaluate(expression, new EvalScope(_runtime, new RowContext(), _parameters), _cancellationToken);
        if (value.IsNull || value.Kind != QValueKind.Scalar || value.Scalar.Kind != GraphValueKind.Integer)
            throw new QueryBindException("BRAID-QUERY-125", $"{clauseName} requires a non-negative integer.");
        var count = value.Scalar.AsInt64();
        if (count < 0 || count > int.MaxValue) throw new QueryBindException("BRAID-QUERY-125", $"{clauseName} is outside the supported range.");
        return (int)count;
    }

    private EvalScope Scope(RowContext row) => new(_runtime, row, _parameters);

    private static IEnumerable<string> CollectPatternVariables(IReadOnlyList<GraphPattern> patterns)
    {
        foreach (var pattern in patterns)
        {
            if (pattern.PathVariable is not null) yield return pattern.PathVariable;
            if (pattern.Part.Start.Variable is not null) yield return pattern.Part.Start.Variable;
            foreach (var (relationship, node) in pattern.Part.Steps)
            {
                if (relationship.Variable is not null) yield return relationship.Variable;
                if (node.Variable is not null) yield return node.Variable;
            }
        }
    }

    private sealed class GroupBucket
    {
        public GroupBucket(string key, QVal[] keyValues, RowContext representative)
        {
            Key = key;
            KeyValues = keyValues;
            RepresentativeRow = representative;
        }

        public string Key { get; }
        public QVal[] KeyValues { get; }
        public RowContext RepresentativeRow { get; }
        public List<RowContext> Rows { get; } = [];
    }

    private sealed class ProjectedRow
    {
        public ProjectedRow(RowContext row, IReadOnlyList<RowContext>? group, Dictionary<string, QVal> values, int index, QVal[] keyValues)
        {
            Row = row;
            Group = group;
            Values = values;
            Index = index;
            KeyValues = keyValues;
        }

        public RowContext Row { get; }
        public IReadOnlyList<RowContext>? Group { get; }
        public Dictionary<string, QVal> Values { get; }
        public int Index { get; }
        public QVal[] KeyValues { get; }
    }
}

