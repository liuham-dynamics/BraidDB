using System.Collections;
using System.Globalization;
using System.Text;
using BraidDB.Internal;
using BraidDB.Internal.Query;
using BraidDB.Internal.Storage;
using BraidDB.Model;
using BraidDB.Values;

namespace BraidDB.Query;

internal enum QValueKind
{
    Null,
    Scalar,
    Node,
    Relationship,
    Path,
    List,
    Map
}

internal sealed class QueryPathData
{
    public QueryPathData(NodeRecord[] nodes, RelationshipRecord[] edges)
    {
        Nodes = nodes;
        Edges = edges;
    }

    public NodeRecord[] Nodes { get; }
    public RelationshipRecord[] Edges { get; }
}

internal readonly struct QVal
{
    private QVal(QValueKind kind, GraphValue scalar, NodeRecord? node, RelationshipRecord? relationship, QueryPathData? path, object? listOrMap)
    {
        Kind = kind;
        Scalar = scalar;
        Node = node;
        Relationship = relationship;
        Path = path;
        ListOrMap = listOrMap;
    }

    public QValueKind Kind { get; }
    public GraphValue Scalar { get; }
    public NodeRecord? Node { get; }
    public RelationshipRecord? Relationship { get; }
    public QueryPathData? Path { get; }
    public object? ListOrMap { get; }

    public bool IsNull => Kind == QValueKind.Null;
    public static QVal Null => new(QValueKind.Null, default, null, null, null, null);
    public static QVal FromScalar(GraphValue value) => new(QValueKind.Scalar, value, null, null, null, null);
    public static QVal FromNode(NodeRecord node) => new(QValueKind.Node, default, node, null, null, null);
    public static QVal FromRelationship(RelationshipRecord relationship) => new(QValueKind.Relationship, default, null, relationship, null, null);
    public static QVal FromPath(QueryPathData path) => new(QValueKind.Path, default, null, null, path, null);
    public static QVal FromList(IReadOnlyList<QVal> values) => new(QValueKind.List, default, null, null, null, values);
    public static QVal FromMap(IReadOnlyDictionary<string, QVal> values) => new(QValueKind.Map, default, null, null, null, values);

    public IReadOnlyList<QVal> AsList() => Kind == QValueKind.List
        ? (IReadOnlyList<QVal>)ListOrMap!
        : Kind == QValueKind.Scalar && Scalar.Kind == GraphValueKind.List
            ? Scalar.AsList().Select(item => FromScalar(item)).ToArray()
            : throw new QueryBindException("BRAID-QUERY-111", "Value is not a list.");

    public IReadOnlyDictionary<string, QVal> AsMap() => Kind == QValueKind.Map
        ? (IReadOnlyDictionary<string, QVal>)ListOrMap!
        : throw new QueryBindException("BRAID-QUERY-111", "Value is not a map.");

    public bool ScalarEquals(QVal other)
    {
        if (Kind != QValueKind.Scalar || other.Kind != QValueKind.Scalar) return false;
        return Scalar.Equals(other.Scalar);
    }
}

internal sealed class RowContext
{
    private readonly Dictionary<string, QVal> _values = new(StringComparer.Ordinal);
    public List<string> Order { get; } = [];

    public QVal Get(string name) => _values.TryGetValue(name, out var value) ? value : QVal.Null;
    public bool Contains(string name) => _values.ContainsKey(name);
    public bool TryGet(string name, out QVal value) => _values.TryGetValue(name, out value);
    public void Set(string name, QVal value)
    {
        if (!_values.ContainsKey(name)) Order.Add(name);
        _values[name] = value;
    }

    public RowContext Clone()
    {
        var clone = new RowContext();
        foreach (var name in Order) clone.Set(name, _values[name]);
        return clone;
    }
}

internal sealed class EvalScope
{
    public EvalScope(ModelRuntime runtime, RowContext row, IReadOnlyDictionary<string, QVal> parameters, IReadOnlyList<RowContext>? group = null)
    {
        Runtime = runtime;
        Row = row;
        Parameters = parameters;
        Group = group;
    }

    public ModelRuntime Runtime { get; }
    public RowContext Row { get; }
    public IReadOnlyDictionary<string, QVal> Parameters { get; }
    public IReadOnlyList<RowContext>? Group { get; }
}

internal enum QTruth
{
    False,
    True,
    Unknown
}

internal static class TextValues
{
    public static IReadOnlyDictionary<string, QVal> ConvertParameters(object? parameters)
    {
        var result = new Dictionary<string, QVal>(StringComparer.Ordinal);
        if (parameters is null) return result;
        if (parameters is IReadOnlyDictionary<string, QVal> typed)
        {
            foreach (var (key, value) in typed) result[key] = value;
            return result;
        }

        if (parameters is IReadOnlyDictionary<string, object?> dictionary)
        {
            foreach (var (key, value) in dictionary) result[key] = FromObject(value, value?.GetType() ?? typeof(object));
            return result;
        }

        if (parameters is IDictionary<string, object?> mutable)
        {
            foreach (var pair in mutable) result[pair.Key] = FromObject(pair.Value, pair.Value?.GetType() ?? typeof(object));
            return result;
        }

        if (parameters is IEnumerable<KeyValuePair<string, object?>> pairs)
        {
            foreach (var pair in pairs) result[pair.Key] = FromObject(pair.Value, pair.Value?.GetType() ?? typeof(object));
            return result;
        }

        var type = parameters.GetType();
        foreach (var property in type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length != 0 || property.GetMethod is null) continue;
            result[property.Name] = FromObject(property.GetValue(parameters), property.PropertyType);
        }

        return result;
    }

    public static QVal FromObject(object? value, Type declaredType)
    {
        if (value is null) return QVal.Null;
        if (value is QVal qval) return qval;
        if (value is GraphValue graph) return QVal.FromScalar(graph);
        if (value is NodeRecord node) return QVal.FromNode(node);
        if (value is RelationshipRecord relationship) return QVal.FromRelationship(relationship);
        var underlying = Nullable.GetUnderlyingType(declaredType) ?? declaredType;
        if (value is IEnumerable enumerable && value is not string && value is not byte[] && value is not ReadOnlyMemory<byte>)
        {
            var elementType = underlying.IsArray ? underlying.GetElementType() ?? typeof(object) : typeof(object);
            if (underlying.IsGenericType && underlying.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                elementType = underlying.GetGenericArguments()[0];
            var items = new List<QVal>();
            foreach (var item in enumerable) items.Add(FromObject(item, elementType));
            return QVal.FromList(items);
        }

        var eval = QueryValueConversions.FromClr(value, declaredType);
        return eval.IsNull ? QVal.Null : QVal.FromScalar(eval.Value);
    }

    public static QTruth ToTruth(QVal value)
    {
        if (value.IsNull) return QTruth.Unknown;
        if (value.Kind != QValueKind.Scalar || value.Scalar.Kind != GraphValueKind.Boolean)
            throw new QueryBindException("BRAID-QUERY-112", "Predicate expressions must evaluate to Boolean.");
        return value.Scalar.AsBoolean() ? QTruth.True : QTruth.False;
    }

    public static object? ToPublic(QVal value, ModelRuntime runtime)
    {
        switch (value.Kind)
        {
            case QValueKind.Null:
                return null;
            case QValueKind.Scalar:
                return GraphValueConvert.ToClr(value.Scalar);
            case QValueKind.Node:
                return ToPublicNode(value.Node!, runtime);
            case QValueKind.Relationship:
                return ToPublicRelationship(value.Relationship!, runtime);
            case QValueKind.Path:
                return new QueryPath(
                    value.Path!.Nodes.Select(node => ToPublicNode(node, runtime)).ToArray(),
                    value.Path.Edges.Select(edge => ToPublicRelationship(edge, runtime)).ToArray());
            case QValueKind.List:
                return value.AsList().Select(item => ToPublic(item, runtime)).ToArray();
            case QValueKind.Map:
                return new System.Collections.ObjectModel.ReadOnlyDictionary<string, object?>(
                    value.AsMap().ToDictionary(pair => pair.Key, pair => ToPublic(pair.Value, runtime), StringComparer.Ordinal));
            default:
                return null;
        }
    }

    public static QueryNode ToPublicNode(NodeRecord node, ModelRuntime runtime)
    {
        var labels = node.LabelIds.Select(runtime.GetLabelName).OrderBy(name => name, StringComparer.Ordinal).ToArray();
        var properties = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (id, value) in node.Properties.OrderBy(pair => pair.Key))
            properties[runtime.GetPropertyName(id)] = GraphValueConvert.ToClr(value);
        return new QueryNode((long)node.Id.Value, labels, properties);
    }

    public static QueryRelationship ToPublicRelationship(RelationshipRecord relationship, ModelRuntime runtime)
    {
        var properties = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (id, value) in relationship.Properties.OrderBy(pair => pair.Key))
            properties[runtime.GetPropertyName(id)] = GraphValueConvert.ToClr(value);
        return new QueryRelationship(
            (long)relationship.Id.Value,
            runtime.GetRelationshipTypeName(relationship.TypeId),
            (long)relationship.Source.Value,
            (long)relationship.Target.Value,
            properties);
    }
}

internal static class TextEvaluator
{
    private static readonly HashSet<string> AggregateFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "count", "sum", "avg", "min", "max", "collect"
    };

    public static bool ContainsAggregate(QExpr expression)
    {
        return expression switch
        {
            FunctionCallExpr call => AggregateFunctions.Contains(call.Name) || call.Arguments.Any(ContainsAggregate),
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

    public static QVal Evaluate(QExpr expression, EvalScope scope, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        switch (expression)
        {
            case LiteralExpr literal:
                return literal.Value switch
                {
                    null => QVal.Null,
                    bool boolean => QVal.FromScalar(GraphValue.From(boolean)),
                    long integer => QVal.FromScalar(GraphValue.From(integer)),
                    double number => QVal.FromScalar(GraphValue.From(number)),
                    string text => QVal.FromScalar(GraphValue.From(text)),
                    GraphValue graph => QVal.FromScalar(graph),
                    _ => throw new QueryBindException("BRAID-QUERY-113", "Unsupported literal value.")
                };
            case ParameterExpr parameter:
                if (!scope.Parameters.TryGetValue(parameter.Name, out var value))
                    throw new QueryBindException("BRAID-QUERY-110", $"Parameter '${parameter.Name}' was not supplied.");
                return value;
            case VariableExpr variable:
                return scope.Row.Get(variable.Name);
            case PropertyExpr property:
                var target = Evaluate(property.Target, scope, cancellationToken);
                return ReadProperty(target, property.Property, scope.Runtime);
            case IndexExpr index:
                var listTarget = Evaluate(index.Target, scope, cancellationToken);
                var indexValue = Evaluate(index.Index, scope, cancellationToken);
                if (listTarget.IsNull || indexValue.IsNull) return QVal.Null;
                if (indexValue.Kind != QValueKind.Scalar || indexValue.Scalar.Kind != GraphValueKind.Integer)
                    throw new QueryBindException("BRAID-QUERY-114", "List index must be an integer.");
                if (listTarget.Kind == QValueKind.Map)
                {
                    if (indexValue.Scalar.Kind != GraphValueKind.String) throw new QueryBindException("BRAID-QUERY-114", "Map key must be a string.");
                    return listTarget.AsMap().TryGetValue(indexValue.Scalar.AsString(), out var mapped) ? mapped : QVal.Null;
                }

                var items = listTarget.AsList();
                var position = indexValue.Scalar.AsInt64();
                if (position < 0) position += items.Count;
                return position >= 0 && position < items.Count ? items[(int)position] : QVal.Null;
            case UnaryExpr unary:
                return EvaluateUnary(unary, scope, cancellationToken);
            case BinaryExpr binary:
                return EvaluateBinary(binary, scope, cancellationToken);
            case IsNullExpr isNull:
                var operand = Evaluate(isNull.Operand, scope, cancellationToken);
                return QVal.FromScalar(GraphValue.From(isNull.Negated ? !operand.IsNull : operand.IsNull));
            case FunctionCallExpr call:
                return EvaluateFunction(call, scope, cancellationToken);
            case ListExpr list:
                return QVal.FromList(list.Items.Select(item => Evaluate(item, scope, cancellationToken)).ToArray());
            case CaseExpr caseExpr:
                return EvaluateCase(caseExpr, scope, cancellationToken);
            case StarExpr:
                throw new QueryBindException("BRAID-QUERY-115", "'*' is only valid inside count(*).");
            default:
                throw new QueryBindException("BRAID-QUERY-113", "Unsupported expression.");
        }
    }

    public static bool PassesFilter(QExpr? predicate, EvalScope scope, CancellationToken cancellationToken)
        => predicate is null || TextValues.ToTruth(Evaluate(predicate, scope, cancellationToken)) == QTruth.True;

    private static QVal EvaluateUnary(UnaryExpr unary, EvalScope scope, CancellationToken cancellationToken)
    {
        var value = Evaluate(unary.Operand, scope, cancellationToken);
        if (unary.Operator == UnaryOperator.Not)
        {
            var truth = TextValues.ToTruth(value);
            return truth == QTruth.Unknown ? QVal.Null : QVal.FromScalar(GraphValue.From(truth == QTruth.False));
        }

        if (value.IsNull) return QVal.Null;
        if (value.Kind != QValueKind.Scalar) throw new QueryBindException("BRAID-QUERY-111", "Numeric negation requires a scalar number.");
        return value.Scalar.Kind switch
        {
            GraphValueKind.Integer => QVal.FromScalar(GraphValue.From(-value.Scalar.AsInt64())),
            GraphValueKind.Float => QVal.FromScalar(GraphValue.From(-value.Scalar.AsDouble())),
            GraphValueKind.Decimal => QVal.FromScalar(GraphValue.From(-value.Scalar.AsDecimal())),
            _ => throw new QueryBindException("BRAID-QUERY-111", "Numeric negation requires a number.")
        };
    }

    private static QVal EvaluateBinary(BinaryExpr binary, EvalScope scope, CancellationToken cancellationToken)
    {
        if (binary.Operator == BinaryOperator.And)
        {
            var leftTruth = TextValues.ToTruth(Evaluate(binary.Left, scope, cancellationToken));
            if (leftTruth == QTruth.False) return QVal.FromScalar(GraphValue.From(false));
            var rightTruth = TextValues.ToTruth(Evaluate(binary.Right, scope, cancellationToken));
            if (rightTruth == QTruth.False) return QVal.FromScalar(GraphValue.From(false));
            return leftTruth == QTruth.True && rightTruth == QTruth.True ? QVal.FromScalar(GraphValue.From(true)) : QVal.Null;
        }

        if (binary.Operator == BinaryOperator.Or)
        {
            var leftTruth = TextValues.ToTruth(Evaluate(binary.Left, scope, cancellationToken));
            if (leftTruth == QTruth.True) return QVal.FromScalar(GraphValue.From(true));
            var rightTruth = TextValues.ToTruth(Evaluate(binary.Right, scope, cancellationToken));
            if (rightTruth == QTruth.True) return QVal.FromScalar(GraphValue.From(true));
            return leftTruth == QTruth.False && rightTruth == QTruth.False ? QVal.FromScalar(GraphValue.From(false)) : QVal.Null;
        }

        var left = Evaluate(binary.Left, scope, cancellationToken);
        var right = Evaluate(binary.Right, scope, cancellationToken);
        if (binary.Operator == BinaryOperator.In) return EvaluateIn(left, right);
        if (left.IsNull || right.IsNull) return QVal.Null;

        return binary.Operator switch
        {
            BinaryOperator.Equal => QVal.FromScalar(GraphValue.From(ValuesEqual(left, right, scope.Runtime))),
            BinaryOperator.NotEqual => QVal.FromScalar(GraphValue.From(!ValuesEqual(left, right, scope.Runtime))),
            BinaryOperator.LessThan => FromComparison(left, right, comparison => comparison < 0),
            BinaryOperator.LessThanOrEqual => FromComparison(left, right, comparison => comparison <= 0),
            BinaryOperator.GreaterThan => FromComparison(left, right, comparison => comparison > 0),
            BinaryOperator.GreaterThanOrEqual => FromComparison(left, right, comparison => comparison >= 0),
            BinaryOperator.Add => Add(left, right),
            BinaryOperator.Subtract or BinaryOperator.Multiply or BinaryOperator.Divide or BinaryOperator.Modulo => Arithmetic(binary.Operator, left, right),
            BinaryOperator.StartsWith => StringPredicate(left, right, static (text, value) => text.StartsWith(value, StringComparison.Ordinal)),
            BinaryOperator.EndsWith => StringPredicate(left, right, static (text, value) => text.EndsWith(value, StringComparison.Ordinal)),
            BinaryOperator.Contains => StringPredicate(left, right, static (text, value) => text.Contains(value, StringComparison.Ordinal)),
            _ => throw new QueryBindException("BRAID-QUERY-113", "Unsupported binary operator.")
        };
    }

    private static QVal EvaluateIn(QVal left, QVal right)
    {
        if (right.IsNull) return QVal.Null;
        if (left.IsNull) return QVal.Null;
        IReadOnlyList<QVal> items;
        try { items = right.AsList(); }
        catch (QueryBindException) { throw new QueryBindException("BRAID-QUERY-116", "IN requires a list on the right-hand side."); }
        var sawNull = false;
        foreach (var item in items)
        {
            if (item.IsNull) { sawNull = true; continue; }
            if (ValuesEqual(left, item, null)) return QVal.FromScalar(GraphValue.From(true));
        }

        return sawNull ? QVal.Null : QVal.FromScalar(GraphValue.From(false));
    }

    private static QVal FromComparison(QVal left, QVal right, Func<int, bool> predicate)
    {
        if (left.Kind != QValueKind.Scalar || right.Kind != QValueKind.Scalar)
            throw new QueryBindException("BRAID-QUERY-111", "Ordering comparisons require scalar values.");
        return QVal.FromScalar(GraphValue.From(predicate(left.Scalar.CompareTo(right.Scalar))));
    }

    private static bool ValuesEqual(QVal left, QVal right, ModelRuntime? runtime)
        => ValuesEqualInternal(left, right, runtime, ignoreNull: false);

    public static bool ValuesEqualForGrouping(QVal left, QVal right, ModelRuntime runtime)
        => ValuesEqualInternal(left, right, runtime, ignoreNull: false);

    private static bool ValuesEqualInternal(QVal left, QVal right, ModelRuntime? runtime, bool ignoreNull)
    {
        if (left.Kind == QValueKind.Scalar && right.Kind == QValueKind.Scalar) return left.Scalar.Equals(right.Scalar);
        if (left.Kind != right.Kind) return false;
        return left.Kind switch
        {
            QValueKind.Node => left.Node!.Id == right.Node!.Id,
            QValueKind.Relationship => left.Relationship!.Id == right.Relationship!.Id,
            QValueKind.Path => left.Path!.Edges.Length == right.Path!.Edges.Length
                && left.Path.Edges.Select(edge => edge.Id).SequenceEqual(right.Path.Edges.Select(edge => edge.Id)),
            QValueKind.List => ListsEqual(left.AsList(), right.AsList(), runtime),
            QValueKind.Map => MapsEqual(left.AsMap(), right.AsMap(), runtime),
            _ => false
        };
    }

    private static bool ListsEqual(IReadOnlyList<QVal> left, IReadOnlyList<QVal> right, ModelRuntime? runtime)
    {
        if (left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
        {
            if (left[i].IsNull != right[i].IsNull) return false;
            if (!left[i].IsNull && !ValuesEqual(left[i], right[i], runtime)) return false;
        }

        return true;
    }

    private static bool MapsEqual(IReadOnlyDictionary<string, QVal> left, IReadOnlyDictionary<string, QVal> right, ModelRuntime? runtime)
    {
        if (left.Count != right.Count) return false;
        foreach (var (key, value) in left)
        {
            if (!right.TryGetValue(key, out var other) || value.IsNull != other.IsNull) return false;
            if (!value.IsNull && !ValuesEqual(value, other, runtime)) return false;
        }

        return true;
    }

    private static QVal Add(QVal left, QVal right)
    {
        if (left.Kind != QValueKind.Scalar || right.Kind != QValueKind.Scalar)
            throw new QueryBindException("BRAID-QUERY-111", "Addition requires scalar values.");
        if (left.Scalar.Kind == GraphValueKind.String && right.Scalar.Kind == GraphValueKind.String)
            return QVal.FromScalar(GraphValue.From(left.Scalar.AsString() + right.Scalar.AsString()));
        return Arithmetic(BinaryOperator.Add, left, right);
    }

    private static QVal Arithmetic(BinaryOperator op, QVal left, QVal right)
    {
        if (left.Kind != QValueKind.Scalar || right.Kind != QValueKind.Scalar)
            throw new QueryBindException("BRAID-QUERY-111", "Arithmetic requires numeric scalar operands.");
        var a = left.Scalar;
        var b = right.Scalar;
        if (!IsNumeric(a.Kind) || !IsNumeric(b.Kind)) throw new QueryBindException("BRAID-QUERY-111", "Arithmetic requires numeric operands.");
        if (a.Kind == GraphValueKind.Decimal || b.Kind == GraphValueKind.Decimal)
        {
            var x = QueryValueConversions.ToDecimal(a);
            var y = QueryValueConversions.ToDecimal(b);
            return QVal.FromScalar(GraphValue.From(op switch
            {
                BinaryOperator.Add => x + y,
                BinaryOperator.Subtract => x - y,
                BinaryOperator.Multiply => x * y,
                BinaryOperator.Divide => y == 0m ? throw new QueryBindException("BRAID-QUERY-117", "Division by zero.") : x / y,
                BinaryOperator.Modulo => y == 0m ? throw new QueryBindException("BRAID-QUERY-117", "Modulo by zero.") : x % y,
                _ => throw new QueryBindException("BRAID-QUERY-111", "Unsupported arithmetic operator.")
            }));
        }

        if (a.Kind == GraphValueKind.Float || b.Kind == GraphValueKind.Float)
        {
            var x = QueryValueConversions.ToDouble(a);
            var y = QueryValueConversions.ToDouble(b);
            return QVal.FromScalar(GraphValue.From(op switch
            {
                BinaryOperator.Add => x + y,
                BinaryOperator.Subtract => x - y,
                BinaryOperator.Multiply => x * y,
                BinaryOperator.Divide => x / y,
                BinaryOperator.Modulo => x % y,
                _ => throw new QueryBindException("BRAID-QUERY-111", "Unsupported arithmetic operator.")
            }));
        }

        var integerLeft = a.AsInt64();
        var integerRight = b.AsInt64();
        return QVal.FromScalar(GraphValue.From(op switch
        {
            BinaryOperator.Add => unchecked(integerLeft + integerRight),
            BinaryOperator.Subtract => unchecked(integerLeft - integerRight),
            BinaryOperator.Multiply => unchecked(integerLeft * integerRight),
            BinaryOperator.Divide => integerRight == 0 ? throw new QueryBindException("BRAID-QUERY-117", "Division by zero.") : integerLeft / integerRight,
            BinaryOperator.Modulo => integerRight == 0 ? throw new QueryBindException("BRAID-QUERY-117", "Modulo by zero.") : integerLeft % integerRight,
            _ => throw new QueryBindException("BRAID-QUERY-111", "Unsupported arithmetic operator.")
        }));
    }

    private static bool IsNumeric(GraphValueKind kind) => kind is GraphValueKind.Integer or GraphValueKind.Float or GraphValueKind.Decimal;

    private static QVal StringPredicate(QVal left, QVal right, Func<string, string, bool> predicate)
    {
        if (left.Kind != QValueKind.Scalar || right.Kind != QValueKind.Scalar
            || left.Scalar.Kind != GraphValueKind.String || right.Scalar.Kind != GraphValueKind.String)
        {
            return QVal.FromScalar(GraphValue.From(false));
        }

        return QVal.FromScalar(GraphValue.From(predicate(left.Scalar.AsString(), right.Scalar.AsString())));
    }

    private static QVal EvaluateCase(CaseExpr caseExpr, EvalScope scope, CancellationToken cancellationToken)
    {
        if (caseExpr.Operand is not null)
        {
            var operand = Evaluate(caseExpr.Operand, scope, cancellationToken);
            foreach (var (when, then) in caseExpr.Branches)
            {
                var candidate = Evaluate(when, scope, cancellationToken);
                if (!operand.IsNull && !candidate.IsNull && ValuesEqual(operand, candidate, scope.Runtime))
                    return Evaluate(then, scope, cancellationToken);
            }
        }
        else
        {
            foreach (var (when, then) in caseExpr.Branches)
            {
                if (TextValues.ToTruth(Evaluate(when, scope, cancellationToken)) == QTruth.True)
                    return Evaluate(then, scope, cancellationToken);
            }
        }

        return caseExpr.Else is null ? QVal.Null : Evaluate(caseExpr.Else, scope, cancellationToken);
    }

    private static QVal EvaluateFunction(FunctionCallExpr call, EvalScope scope, CancellationToken cancellationToken)
    {
        var name = call.Name.ToLowerInvariant();
        if (AggregateFunctions.Contains(name))
        {
            if (scope.Group is null) throw new QueryBindException("BRAID-QUERY-118", $"Aggregate function '{call.Name}' is only valid in a grouped RETURN projection.");
            return EvaluateAggregate(name, call, scope, cancellationToken);
        }

        if (name == "coalesce")
        {
            foreach (var argument in call.Arguments)
            {
                var candidate = Evaluate(argument, scope, cancellationToken);
                if (!candidate.IsNull) return candidate;
            }

            return QVal.Null;
        }
        if (name == "nullif")
        {
            RequireArity(call, 2);
            var left = Evaluate(call.Arguments[0], scope, cancellationToken);
            var right = Evaluate(call.Arguments[1], scope, cancellationToken);
            if (left.IsNull) return QVal.Null;
            return !right.IsNull && ValuesEqual(left, right, scope.Runtime) ? QVal.Null : left;
        }

        var args = call.Arguments.Select(argument => Evaluate(argument, scope, cancellationToken)).ToArray();
        switch (name)
        {
            case "tostring":
                RequireArity(call, 1);
                return args[0].IsNull ? QVal.Null : QVal.FromScalar(GraphValue.From(ToDisplayString(args[0], scope.Runtime)));
            case "tolower":
                RequireArity(call, 1);
                return args[0].IsNull ? QVal.Null : QVal.FromScalar(GraphValue.From(RequireString(args[0], call.Name).ToLowerInvariant()));
            case "toupper":
                RequireArity(call, 1);
                return args[0].IsNull ? QVal.Null : QVal.FromScalar(GraphValue.From(RequireString(args[0], call.Name).ToUpperInvariant()));
            case "size":
            case "length":
                RequireArity(call, 1);
                if (args[0].IsNull) return QVal.Null;
                if (args[0].Kind == QValueKind.Path) return QVal.FromScalar(GraphValue.From((long)args[0].Path!.Edges.Length));
                if (args[0].Kind == QValueKind.List) return QVal.FromScalar(GraphValue.From((long)args[0].AsList().Count));
                if (args[0].Kind == QValueKind.Scalar && args[0].Scalar.Kind == GraphValueKind.String)
                    return QVal.FromScalar(GraphValue.From((long)args[0].Scalar.AsString().Length));
                if (args[0].Kind == QValueKind.Scalar && args[0].Scalar.Kind == GraphValueKind.List)
                    return QVal.FromScalar(GraphValue.From((long)args[0].Scalar.AsList().Count));
                throw new QueryBindException("BRAID-QUERY-119", $"{call.Name} requires a string, list, or path.");
            case "startswith":
                RequireArity(call, 2);
                return StringFunction(args[0], args[1], static (text, value) => text.StartsWith(value, StringComparison.Ordinal));
            case "endswith":
                RequireArity(call, 2);
                return StringFunction(args[0], args[1], static (text, value) => text.EndsWith(value, StringComparison.Ordinal));
            case "contains":
                RequireArity(call, 2);
                return StringFunction(args[0], args[1], static (text, value) => text.Contains(value, StringComparison.Ordinal));
            case "id":
            case "element_id":
                RequireArity(call, 1);
                return args[0] switch
                {
                    { IsNull: true } => QVal.Null,
                    { Kind: QValueKind.Node } => QVal.FromScalar(GraphValue.From(args[0].Node!.Id.Value.ToString(CultureInfo.InvariantCulture))),
                    { Kind: QValueKind.Relationship } => QVal.FromScalar(GraphValue.From(args[0].Relationship!.Id.Value.ToString(CultureInfo.InvariantCulture))),
                    _ => throw new QueryBindException("BRAID-QUERY-119", $"{call.Name} requires a node or relationship.")
                };
            case "labels":
                RequireArity(call, 1);
                if (args[0].IsNull) return QVal.Null;
                if (args[0].Kind != QValueKind.Node) throw new QueryBindException("BRAID-QUERY-119", "labels() requires a node.");
                return QVal.FromList(args[0].Node!.LabelIds.Select(id => QVal.FromScalar(GraphValue.From(scope.Runtime.GetLabelName(id)))).ToArray());
            case "type":
                RequireArity(call, 1);
                if (args[0].IsNull) return QVal.Null;
                if (args[0].Kind != QValueKind.Relationship) throw new QueryBindException("BRAID-QUERY-119", "type() requires a relationship.");
                return QVal.FromScalar(GraphValue.From(scope.Runtime.GetRelationshipTypeName(args[0].Relationship!.TypeId)));
            case "properties":
                RequireArity(call, 1);
                if (args[0].IsNull) return QVal.Null;
                return QVal.FromMap(PropertiesMap(args[0], scope.Runtime));
            case "path_length":
                RequireArity(call, 1);
                if (args[0].IsNull) return QVal.Null;
                if (args[0].Kind != QValueKind.Path) throw new QueryBindException("BRAID-QUERY-119", $"{call.Name} requires a path.");
                return QVal.FromScalar(GraphValue.From((long)args[0].Path!.Edges.Length));
            case "vertices":
            case "nodes":
                RequireArity(call, 1);
                if (args[0].IsNull) return QVal.Null;
                if (args[0].Kind != QValueKind.Path) throw new QueryBindException("BRAID-QUERY-119", $"{call.Name} requires a path.");
                return QVal.FromList(args[0].Path!.Nodes.Select(QVal.FromNode).ToArray());
            case "edges":
            case "relationships":
                RequireArity(call, 1);
                if (args[0].IsNull) return QVal.Null;
                if (args[0].Kind != QValueKind.Path) throw new QueryBindException("BRAID-QUERY-119", $"{call.Name} requires a path.");
                return QVal.FromList(args[0].Path!.Edges.Select(QVal.FromRelationship).ToArray());
            default:
                throw new UnsupportedFeatureException("BRAID-QUERY-122", $"Function '{call.Name}' is not supported by the v1.0 text subset.");
        }
    }

    private static QVal EvaluateAggregate(string name, FunctionCallExpr call, EvalScope scope, CancellationToken cancellationToken)
    {
        var rows = scope.Group!;
        if (name == "count")
        {
            if (call.Arguments.Count == 1 && call.Arguments[0] is StarExpr) return QVal.FromScalar(GraphValue.From((long)rows.Count));
            RequireArity(call, 1);
            var values = EvaluateAggregateValues(call.Arguments[0], rows, scope, call.Distinct, cancellationToken);
            return QVal.FromScalar(GraphValue.From((long)values.Count));
        }

        RequireArity(call, 1);
        var collected = EvaluateAggregateValues(call.Arguments[0], rows, scope, call.Distinct, cancellationToken);
        if (name == "collect") return QVal.FromList(collected);
        if (collected.Count == 0) return QVal.Null;
        if (name is "sum" or "avg")
        {
            var hasDecimal = collected.Any(value => value.Kind == QValueKind.Scalar && value.Scalar.Kind == GraphValueKind.Decimal);
            var hasFloat = collected.Any(value => value.Kind == QValueKind.Scalar && value.Scalar.Kind == GraphValueKind.Float);
            if (collected.Any(value => value.Kind != QValueKind.Scalar || !IsNumeric(value.Scalar.Kind)))
                throw new QueryBindException("BRAID-QUERY-111", $"{name} requires numeric values.");
            if (hasDecimal)
            {
                var sum = collected.Sum(value => QueryValueConversions.ToDecimal(value.Scalar));
                return QVal.FromScalar(GraphValue.From(name == "avg" ? sum / collected.Count : sum));
            }

            if (hasFloat)
            {
                var sum = collected.Sum(value => QueryValueConversions.ToDouble(value.Scalar));
                return QVal.FromScalar(GraphValue.From(name == "avg" ? sum / collected.Count : sum));
            }

            var integerSum = collected.Sum(value => value.Scalar.AsInt64());
            return name == "avg"
                ? QVal.FromScalar(GraphValue.From(integerSum / (double)collected.Count))
                : QVal.FromScalar(GraphValue.From(integerSum));
        }

        if (name is "min" or "max")
        {
            var best = collected[0];
            foreach (var value in collected.Skip(1))
            {
                if (value.Kind != QValueKind.Scalar || best.Kind != QValueKind.Scalar)
                    throw new QueryBindException("BRAID-QUERY-111", $"{name} requires comparable scalar values.");
                var comparison = value.Scalar.CompareTo(best.Scalar);
                if (name == "min" ? comparison < 0 : comparison > 0) best = value;
            }

            return best;
        }

        throw new UnsupportedFeatureException("BRAID-QUERY-122", $"Aggregate '{name}' is not supported.");
    }

    private static List<QVal> EvaluateAggregateValues(QExpr argument, IReadOnlyList<RowContext> rows, EvalScope outer, bool distinct, CancellationToken cancellationToken)
    {
        var values = new List<QVal>();
        var seen = new List<QVal>();
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var scope = new EvalScope(outer.Runtime, row, outer.Parameters);
            var value = Evaluate(argument, scope, cancellationToken);
            if (value.IsNull) continue;
            if (distinct && seen.Any(existing => ValuesEqual(existing, value, outer.Runtime))) continue;
            if (distinct) seen.Add(value);
            values.Add(value);
        }

        return values;
    }

    private static IReadOnlyDictionary<string, QVal> PropertiesMap(QVal target, ModelRuntime runtime)
    {
        var result = new Dictionary<string, QVal>(StringComparer.Ordinal);
        if (target.Kind == QValueKind.Node)
        {
            foreach (var (id, value) in target.Node!.Properties) result[runtime.GetPropertyName(id)] = QVal.FromScalar(value);
            return result;
        }

        if (target.Kind == QValueKind.Relationship)
        {
            foreach (var (id, value) in target.Relationship!.Properties) result[runtime.GetPropertyName(id)] = QVal.FromScalar(value);
            return result;
        }

        throw new QueryBindException("BRAID-QUERY-119", "properties() requires a node or relationship.");
    }

    private static QVal StringFunction(QVal left, QVal right, Func<string, string, bool> predicate)
    {
        if (left.IsNull || right.IsNull) return QVal.Null;
        return StringPredicate(left, right, predicate);
    }

    private static string RequireString(QVal value, string function)
    {
        if (value.Kind != QValueKind.Scalar || value.Scalar.Kind != GraphValueKind.String)
            throw new QueryBindException("BRAID-QUERY-119", $"{function} requires a string operand.");
        return value.Scalar.AsString();
    }

    private static string ToDisplayString(QVal value, ModelRuntime runtime)
    {
        if (value.Kind == QValueKind.Scalar) return value.Scalar.ToString();
        if (value.Kind == QValueKind.Node) return TextValues.ToPublicNode(value.Node!, runtime).Id;
        if (value.Kind == QValueKind.Relationship) return TextValues.ToPublicRelationship(value.Relationship!, runtime).Id;
        if (value.Kind == QValueKind.Path) return string.Join(":", value.Path!.Nodes.Select(node => node.Id.Value.ToString(CultureInfo.InvariantCulture)));
        var publicValue = TextValues.ToPublic(value, runtime);
        return Convert.ToString(publicValue, CultureInfo.InvariantCulture) ?? string.Empty;
    }

    public static QVal ReadProperty(QVal target, string property, ModelRuntime runtime)
    {
        if (target.IsNull) return QVal.Null;
        if (target.Kind == QValueKind.Map) return target.AsMap().TryGetValue(property, out var mapValue) ? mapValue : QVal.Null;
        if (target.Kind == QValueKind.Node)
        {
            var node = target.Node!;
            var type = runtime.FindNodeTypeByPrimaryLabel(node.PrimaryLabelId);
            int propertyId;
            if (type is not null && type.Properties.ByName.TryGetValue(property, out var typedId)) propertyId = typedId;
            else if (!runtime.TryGetPropertyId(property, out propertyId)) return QVal.Null;
            return node.TryGetProperty(propertyId, out var value) ? QVal.FromScalar(value) : QVal.Null;
        }

        if (target.Kind == QValueKind.Relationship)
        {
            var relationship = target.Relationship!;
            var type = runtime.FindRelationshipTypeByTypeId(relationship.TypeId);
            int propertyId;
            if (type is not null && type.Properties.ByName.TryGetValue(property, out var typedId)) propertyId = typedId;
            else if (!runtime.TryGetPropertyId(property, out propertyId)) return QVal.Null;
            return relationship.TryGetProperty(propertyId, out var value) ? QVal.FromScalar(value) : QVal.Null;
        }

        throw new QueryBindException("BRAID-QUERY-119", "Property access requires a node, relationship, or map.");
    }

    private static void RequireArity(FunctionCallExpr call, int arity)
    {
        if (call.Arguments.Count != arity)
            throw new QueryBindException("BRAID-QUERY-123", $"Function '{call.Name}' expects {arity} argument(s) but received {call.Arguments.Count}.");
    }
}

