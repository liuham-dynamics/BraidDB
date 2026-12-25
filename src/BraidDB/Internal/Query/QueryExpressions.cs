using System.Collections;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using BraidDB.Model;
using BraidDB.Values;

namespace BraidDB.Internal.Query;

internal readonly struct EvalValue
{
    private EvalValue(bool isNull, GraphValue value, Type clrType)
    {
        IsNull = isNull;
        Value = value;
        ClrType = clrType;
    }

    public bool IsNull { get; }
    public GraphValue Value { get; }
    public Type ClrType { get; }

    public static EvalValue Null(Type clrType) => new(true, default, clrType);

    public static EvalValue Present(GraphValue value, Type clrType) => new(false, value, clrType);

    public bool AsBool() => !IsNull && Value.Kind == GraphValueKind.Boolean && Value.AsBoolean();
}

internal readonly struct EvalContext
{
    public EvalContext(NodeRecord node)
    {
        Node = node;
        Relationship = null;
    }

    public EvalContext(RelationshipRecord relationship)
    {
        Node = null;
        Relationship = relationship;
    }

    public NodeRecord? Node { get; }
    public RelationshipRecord? Relationship { get; }
}

internal sealed class ParameterBinding
{
    public ParameterBinding(NodeTypeRuntime nodeType)
    {
        NodeType = nodeType;
        Properties = nodeType.Properties;
        IsRelationship = false;
    }

    public ParameterBinding(RelationshipTypeRuntime relationshipType)
    {
        RelationshipType = relationshipType;
        Properties = relationshipType.Properties;
        IsRelationship = true;
    }

    public bool IsRelationship { get; }
    public NodeTypeRuntime? NodeType { get; }
    public RelationshipTypeRuntime? RelationshipType { get; }
    public PropertySetRuntime Properties { get; }
    public ParameterExpression? Parameter { get; set; }
}

internal abstract class ValueNode
{
    public abstract EvalValue Evaluate(in EvalContext context);

    public abstract void AppendShape(StringBuilder builder);
}

internal sealed class ConstantValueNode : ValueNode
{
    private readonly EvalValue _value;
    private readonly string _shape;

    public ConstantValueNode(EvalValue value, string shape)
    {
        _value = value;
        _shape = shape;
    }

    public EvalValue Value => _value;

    public override EvalValue Evaluate(in EvalContext context) => _value;

    public override void AppendShape(StringBuilder builder) => builder.Append(_shape);
}

internal sealed class PropertyValueNode : ValueNode
{
    private readonly bool _isRelationship;
    private readonly PropertyRuntime _property;

    public PropertyValueNode(bool isRelationship, PropertyRuntime property)
    {
        _isRelationship = isRelationship;
        _property = property;
    }

    public bool IsRelationship => _isRelationship;

    public PropertyRuntime Property => _property;

    public override EvalValue Evaluate(in EvalContext context)
    {
        var clrType = _property.Definition.ClrType;
        var found = false;
        var value = default(GraphValue);
        if (_isRelationship)
        {
            if (context.Relationship is not null && context.Relationship.TryGetProperty(_property.Id, out var stored)) { found = true; value = stored; }
        }
        else if (context.Node is not null && context.Node.TryGetProperty(_property.Id, out var storedNode)) { found = true; value = storedNode; }

        if (found) return EvalValue.Present(value, clrType);
        if (_property.IsNullableClr) return EvalValue.Null(clrType);
        return EvalValue.Present(QueryValueConversions.DefaultGraphValue(_property), clrType);
    }

    public override void AppendShape(StringBuilder builder)
    {
        builder.Append(_isRelationship ? "rprop:" : "nprop:").Append(_property.Id.ToString(CultureInfo.InvariantCulture));
    }
}

internal sealed class HasValueNode : ValueNode
{
    private readonly ValueNode _inner;

    public HasValueNode(ValueNode inner) => _inner = inner;

    public override EvalValue Evaluate(in EvalContext context)
        => EvalValue.Present(GraphValue.From(!_inner.Evaluate(context).IsNull), typeof(bool));

    public override void AppendShape(StringBuilder builder)
    {
        builder.Append("has(");
        _inner.AppendShape(builder);
        builder.Append(')');
    }
}

internal sealed class NullableValueNode : ValueNode
{
    private readonly ValueNode _inner;

    public NullableValueNode(ValueNode inner) => _inner = inner;

    public ValueNode Inner => _inner;

    public override EvalValue Evaluate(in EvalContext context) => _inner.Evaluate(context);

    public override void AppendShape(StringBuilder builder)
    {
        builder.Append("value(");
        _inner.AppendShape(builder);
        builder.Append(')');
    }
}

internal sealed class ConvertNode : ValueNode
{
    private readonly ValueNode _inner;
    private readonly Type _targetType;

    public ConvertNode(ValueNode inner, Type targetType)
    {
        _inner = inner;
        _targetType = targetType;
    }

    public ValueNode Inner => _inner;
    public Type TargetType => _targetType;

    public override EvalValue Evaluate(in EvalContext context)
        => QueryValueConversions.ConvertValue(_inner.Evaluate(context), _targetType);

    public override void AppendShape(StringBuilder builder)
    {
        builder.Append("conv:").Append(QueryValueConversions.ShapeTypeName(_targetType)).Append('(');
        _inner.AppendShape(builder);
        builder.Append(')');
    }
}

internal sealed class EnumNumericNode : ValueNode
{
    private readonly ValueNode _inner;
    private readonly Type _enumType;
    private readonly Type _targetType;

    public EnumNumericNode(ValueNode inner, Type enumType, Type targetType)
    {
        _inner = inner;
        _enumType = enumType;
        _targetType = targetType;
    }

    public override EvalValue Evaluate(in EvalContext context)
    {
        var value = _inner.Evaluate(context);
        if (value.IsNull) return EvalValue.Null(_targetType);
        if (value.Value.Kind != GraphValueKind.String) throw new QueryTranslationException("BRAID-QUERY-011", "Enum predicate evaluation expected a stored enum name string.");
        var parsed = Enum.Parse(_enumType, value.Value.AsString(), ignoreCase: false);
        var numeric = Convert.ChangeType(parsed, Enum.GetUnderlyingType(_enumType), CultureInfo.InvariantCulture);
        return QueryValueConversions.FromClr(numeric, _targetType);
    }

    public override void AppendShape(StringBuilder builder)
    {
        builder.Append("enum:").Append(_enumType.Name).Append(':').Append(QueryValueConversions.ShapeTypeName(_targetType)).Append('(');
        _inner.AppendShape(builder);
        builder.Append(')');
    }
}

internal sealed class NotNode : ValueNode
{
    private readonly ValueNode _inner;

    public NotNode(ValueNode inner) => _inner = inner;

    public override EvalValue Evaluate(in EvalContext context)
    {
        var value = _inner.Evaluate(context);
        if (value.IsNull) return EvalValue.Null(typeof(bool));
        if (value.Value.Kind != GraphValueKind.Boolean) throw new QueryTranslationException("BRAID-QUERY-011", "Boolean '!' requires a Boolean operand.");
        return EvalValue.Present(GraphValue.From(!value.Value.AsBoolean()), typeof(bool));
    }

    public override void AppendShape(StringBuilder builder)
    {
        builder.Append("not(");
        _inner.AppendShape(builder);
        builder.Append(')');
    }
}

internal sealed class NegateNode : ValueNode
{
    private readonly ValueNode _inner;
    private readonly bool _checked;

    public NegateNode(ValueNode inner, bool isChecked)
    {
        _inner = inner;
        _checked = isChecked;
    }

    public override EvalValue Evaluate(in EvalContext context)
    {
        var value = _inner.Evaluate(context);
        if (value.IsNull) return EvalValue.Null(value.ClrType);
        if (value.Value.Kind == GraphValueKind.Integer)
        {
            var integer = _checked ? checked(-value.Value.AsInt64()) : -value.Value.AsInt64();
            return EvalValue.Present(GraphValue.From(integer), value.ClrType);
        }

        if (value.Value.Kind == GraphValueKind.Float) return EvalValue.Present(GraphValue.From(-value.Value.AsDouble()), value.ClrType);
        if (value.Value.Kind == GraphValueKind.Decimal) return EvalValue.Present(GraphValue.From(-value.Value.AsDecimal()), value.ClrType);
        throw new QueryTranslationException("BRAID-QUERY-011", "Unary numeric negation requires an Integer, Float, or Decimal operand.");
    }

    public override void AppendShape(StringBuilder builder)
    {
        builder.Append(_checked ? "negChecked(" : "neg(");
        _inner.AppendShape(builder);
        builder.Append(')');
    }
}

internal sealed class BoolBinaryNode : ValueNode
{
    private readonly ExpressionType _op;
    private readonly ValueNode _left;
    private readonly ValueNode _right;

    public BoolBinaryNode(ExpressionType op, ValueNode left, ValueNode right)
    {
        _op = op;
        _left = left;
        _right = right;
    }

    public ExpressionType Operator => _op;
    public ValueNode Left => _left;
    public ValueNode Right => _right;

    public override EvalValue Evaluate(in EvalContext context)
    {
        var left = _left.Evaluate(context);
        var leftBool = !left.IsNull && left.Value.Kind == GraphValueKind.Boolean && left.Value.AsBoolean();
        if (_op == ExpressionType.AndAlso)
        {
            if (!leftBool) return EvalValue.Present(GraphValue.From(false), typeof(bool));
            var right = _right.Evaluate(context);
            return EvalValue.Present(GraphValue.From(!right.IsNull && right.Value.Kind == GraphValueKind.Boolean && right.Value.AsBoolean()), typeof(bool));
        }

        if (leftBool) return EvalValue.Present(GraphValue.From(true), typeof(bool));
        var other = _right.Evaluate(context);
        return EvalValue.Present(GraphValue.From(!other.IsNull && other.Value.Kind == GraphValueKind.Boolean && other.Value.AsBoolean()), typeof(bool));
    }

    public override void AppendShape(StringBuilder builder)
    {
        builder.Append(_op == ExpressionType.AndAlso ? "and(" : "or(");
        _left.AppendShape(builder);
        builder.Append(',');
        _right.AppendShape(builder);
        builder.Append(')');
    }
}

internal sealed class CompareNode : ValueNode
{
    private readonly ExpressionType _op;
    private readonly ValueNode _left;
    private readonly ValueNode _right;

    public CompareNode(ExpressionType op, ValueNode left, ValueNode right)
    {
        _op = op;
        _left = left;
        _right = right;
    }

    public ExpressionType Operator => _op;
    public ValueNode Left => _left;
    public ValueNode Right => _right;

    public override EvalValue Evaluate(in EvalContext context)
    {
        var left = _left.Evaluate(context);
        var right = _right.Evaluate(context);
        bool result;
        switch (_op)
        {
            case ExpressionType.Equal:
                result = left.IsNull || right.IsNull ? left.IsNull && right.IsNull : left.Value.Equals(right.Value);
                break;
            case ExpressionType.NotEqual:
                result = left.IsNull || right.IsNull ? !(left.IsNull && right.IsNull) : !left.Value.Equals(right.Value);
                break;
            default:
                if (left.IsNull || right.IsNull)
                {
                    result = false;
                }
                else
                {
                    var comparison = left.Value.CompareTo(right.Value);
                    result = _op switch
                    {
                        ExpressionType.LessThan => comparison < 0,
                        ExpressionType.LessThanOrEqual => comparison <= 0,
                        ExpressionType.GreaterThan => comparison > 0,
                        ExpressionType.GreaterThanOrEqual => comparison >= 0,
                        _ => false
                    };
                }

                break;
        }

        return EvalValue.Present(GraphValue.From(result), typeof(bool));
    }

    public override void AppendShape(StringBuilder builder)
    {
        builder.Append("cmp:").Append(_op).Append('(');
        _left.AppendShape(builder);
        builder.Append(',');
        _right.AppendShape(builder);
        builder.Append(')');
    }
}

internal sealed class ArithmeticNode : ValueNode
{
    private readonly ExpressionType _op;
    private readonly ValueNode _left;
    private readonly ValueNode _right;

    public ArithmeticNode(ExpressionType op, ValueNode left, ValueNode right)
    {
        _op = op;
        _left = left;
        _right = right;
    }

    public override EvalValue Evaluate(in EvalContext context)
    {
        var left = _left.Evaluate(context);
        var right = _right.Evaluate(context);
        if (left.IsNull || right.IsNull) return EvalValue.Null(left.ClrType);

        if (_op == ExpressionType.Add && left.Value.Kind == GraphValueKind.String && right.Value.Kind == GraphValueKind.String)
            return EvalValue.Present(GraphValue.From(string.Concat(left.Value.AsString(), right.Value.AsString())), typeof(string));

        if (left.Value.Kind == GraphValueKind.Decimal || right.Value.Kind == GraphValueKind.Decimal)
        {
            var a = QueryValueConversions.ToDecimal(left.Value);
            var b = QueryValueConversions.ToDecimal(right.Value);
            var result = _op switch
            {
                ExpressionType.Add => a + b,
                ExpressionType.Subtract => a - b,
                ExpressionType.Multiply => a * b,
                ExpressionType.Divide => a / b,
                ExpressionType.Modulo => a % b,
                _ => throw new QueryTranslationException("BRAID-QUERY-011", "Unsupported arithmetic operator.")
            };
            return EvalValue.Present(GraphValue.From(result), left.ClrType);
        }

        if (left.Value.Kind == GraphValueKind.Float || right.Value.Kind == GraphValueKind.Float)
        {
            var a = QueryValueConversions.ToDouble(left.Value);
            var b = QueryValueConversions.ToDouble(right.Value);
            var result = _op switch
            {
                ExpressionType.Add => a + b,
                ExpressionType.Subtract => a - b,
                ExpressionType.Multiply => a * b,
                ExpressionType.Divide => a / b,
                ExpressionType.Modulo => a % b,
                _ => throw new QueryTranslationException("BRAID-QUERY-011", "Unsupported arithmetic operator.")
            };
            return EvalValue.Present(GraphValue.From(result), left.ClrType);
        }

        if (left.Value.Kind == GraphValueKind.Integer && right.Value.Kind == GraphValueKind.Integer)
        {
            var a = left.Value.AsInt64();
            var b = right.Value.AsInt64();
            var result = _op switch
            {
                ExpressionType.Add => unchecked(a + b),
                ExpressionType.Subtract => unchecked(a - b),
                ExpressionType.Multiply => unchecked(a * b),
                ExpressionType.Divide => a / b,
                ExpressionType.Modulo => a % b,
                _ => throw new QueryTranslationException("BRAID-QUERY-011", "Unsupported arithmetic operator.")
            };
            return EvalValue.Present(GraphValue.From(result), left.ClrType);
        }

        throw new QueryTranslationException("BRAID-QUERY-011", "Arithmetic requires numeric operands or two String operands for '+'.");
    }

    public override void AppendShape(StringBuilder builder)
    {
        builder.Append("arith:").Append(_op).Append('(');
        _left.AppendShape(builder);
        builder.Append(',');
        _right.AppendShape(builder);
        builder.Append(')');
    }
}

internal sealed class ConditionalValueNode : ValueNode
{
    private readonly ValueNode _test;
    private readonly ValueNode _whenTrue;
    private readonly ValueNode _whenFalse;

    public ConditionalValueNode(ValueNode test, ValueNode whenTrue, ValueNode whenFalse)
    {
        _test = test;
        _whenTrue = whenTrue;
        _whenFalse = whenFalse;
    }

    public override EvalValue Evaluate(in EvalContext context)
        => _test.Evaluate(context).AsBool() ? _whenTrue.Evaluate(context) : _whenFalse.Evaluate(context);

    public override void AppendShape(StringBuilder builder)
    {
        builder.Append("cond(");
        _test.AppendShape(builder);
        builder.Append(',');
        _whenTrue.AppendShape(builder);
        builder.Append(',');
        _whenFalse.AppendShape(builder);
        builder.Append(')');
    }
}

internal sealed class CoalesceNode : ValueNode
{
    private readonly ValueNode _left;
    private readonly ValueNode _right;

    public CoalesceNode(ValueNode left, ValueNode right)
    {
        _left = left;
        _right = right;
    }

    public override EvalValue Evaluate(in EvalContext context)
    {
        var left = _left.Evaluate(context);
        return left.IsNull ? _right.Evaluate(context) : left;
    }

    public override void AppendShape(StringBuilder builder)
    {
        builder.Append("coalesce(");
        _left.AppendShape(builder);
        builder.Append(',');
        _right.AppendShape(builder);
        builder.Append(')');
    }
}

internal sealed class StringMethodNode : ValueNode
{
    private readonly string _method;
    private readonly ValueNode _receiver;
    private readonly ValueNode _argument;

    public StringMethodNode(string method, ValueNode receiver, ValueNode argument)
    {
        _method = method;
        _receiver = receiver;
        _argument = argument;
    }

    public string Method => _method;
    public ValueNode Receiver => _receiver;
    public ValueNode Argument => _argument;

    public override EvalValue Evaluate(in EvalContext context)
    {
        var receiver = _receiver.Evaluate(context);
        var argument = _argument.Evaluate(context);
        if (receiver.IsNull || receiver.Value.Kind != GraphValueKind.String || argument.IsNull || argument.Value.Kind != GraphValueKind.String)
            return EvalValue.Present(GraphValue.From(false), typeof(bool));

        var text = receiver.Value.AsString();
        var value = argument.Value.AsString();
        var result = _method switch
        {
            "Contains" => text.Contains(value, StringComparison.Ordinal),
            "StartsWith" => text.StartsWith(value, StringComparison.Ordinal),
            "EndsWith" => text.EndsWith(value, StringComparison.Ordinal),
            _ => false
        };
        return EvalValue.Present(GraphValue.From(result), typeof(bool));
    }

    public override void AppendShape(StringBuilder builder)
    {
        builder.Append("str:").Append(_method).Append('(');
        _receiver.AppendShape(builder);
        builder.Append(',');
        _argument.AppendShape(builder);
        builder.Append(')');
    }
}

internal sealed class StringIsNullOrEmptyNode : ValueNode
{
    private readonly ValueNode _argument;

    public StringIsNullOrEmptyNode(ValueNode argument) => _argument = argument;

    public override EvalValue Evaluate(in EvalContext context)
    {
        var value = _argument.Evaluate(context);
        var result = value.IsNull || (value.Value.Kind == GraphValueKind.String && value.Value.AsString().Length == 0);
        return EvalValue.Present(GraphValue.From(result), typeof(bool));
    }

    public override void AppendShape(StringBuilder builder)
    {
        builder.Append("strnull(");
        _argument.AppendShape(builder);
        builder.Append(')');
    }
}

internal sealed class PropertyListContainsNode : ValueNode
{
    private readonly ValueNode _receiver;
    private readonly ValueNode _item;

    public PropertyListContainsNode(ValueNode receiver, ValueNode item)
    {
        _receiver = receiver;
        _item = item;
    }

    public override EvalValue Evaluate(in EvalContext context)
    {
        var receiver = _receiver.Evaluate(context);
        var item = _item.Evaluate(context);
        if (receiver.IsNull || item.IsNull) return EvalValue.Present(GraphValue.From(false), typeof(bool));

        if (receiver.Value.Kind == GraphValueKind.List)
        {
            foreach (var element in receiver.Value.AsList())
            {
                if (element.Equals(item.Value)) return EvalValue.Present(GraphValue.From(true), typeof(bool));
            }

            return EvalValue.Present(GraphValue.From(false), typeof(bool));
        }

        if (receiver.Value.Kind == GraphValueKind.Bytes && item.Value.Kind == GraphValueKind.Integer)
        {
            var integer = item.Value.AsInt64();
            if (integer is < byte.MinValue or > byte.MaxValue) return EvalValue.Present(GraphValue.From(false), typeof(bool));
            foreach (var element in receiver.Value.AsBytes())
            {
                if (element == integer) return EvalValue.Present(GraphValue.From(true), typeof(bool));
            }
        }

        return EvalValue.Present(GraphValue.From(false), typeof(bool));
    }

    public override void AppendShape(StringBuilder builder)
    {
        builder.Append("listhas(");
        _receiver.AppendShape(builder);
        builder.Append(',');
        _item.AppendShape(builder);
        builder.Append(')');
    }
}

internal sealed class CapturedListContainsNode : ValueNode
{
    private readonly EvalValue[] _items;
    private readonly ValueNode _item;

    public CapturedListContainsNode(EvalValue[] items, ValueNode item)
    {
        _items = items;
        _item = item;
    }

    public override EvalValue Evaluate(in EvalContext context)
    {
        var item = _item.Evaluate(context);
        var found = false;
        foreach (var candidate in _items)
        {
            if (candidate.IsNull || item.IsNull)
            {
                if (candidate.IsNull && item.IsNull)
                {
                    found = true;
                    break;
                }
            }
            else if (candidate.Value.Equals(item.Value))
            {
                found = true;
                break;
            }
        }

        return EvalValue.Present(GraphValue.From(found), typeof(bool));
    }

    public override void AppendShape(StringBuilder builder)
    {
        builder.Append("listcontains(");
        _item.AppendShape(builder);
        builder.Append(')');
    }
}

internal static class QueryExpressions
{
    public static bool EvaluatePredicate(ValueNode predicate, in EvalContext context)
    {
        var value = predicate.Evaluate(context);
        if (value.IsNull) return false;
        if (value.Value.Kind != GraphValueKind.Boolean) throw new QueryTranslationException("BRAID-QUERY-011", "Predicate did not evaluate to a Boolean value.");
        return value.Value.AsBoolean();
    }

    public static string Shape(ValueNode node)
    {
        var builder = new StringBuilder();
        node.AppendShape(builder);
        return builder.ToString();
    }
}

internal static class QueryValueConversions
{
    public static GraphValue DefaultGraphValue(PropertyRuntime property)
    {
        var type = Nullable.GetUnderlyingType(property.Definition.ClrType) ?? property.Definition.ClrType;
        if (type.IsEnum)
        {
            var zero = Enum.ToObject(type, 0);
            return GraphValue.From(Convert.ToString(zero, CultureInfo.InvariantCulture) ?? "0");
        }

        if (type == typeof(bool)) return GraphValue.From(false);
        if (type == typeof(sbyte) || type == typeof(byte) || type == typeof(short) || type == typeof(ushort)
            || type == typeof(int) || type == typeof(uint) || type == typeof(long) || type == typeof(ulong))
            return GraphValue.From(0L);
        if (type == typeof(float) || type == typeof(double)) return GraphValue.From(0d);
        if (type == typeof(decimal)) return GraphValue.From(0m);
        if (type == typeof(Guid)) return GraphValue.From(Guid.Empty);
        if (type == typeof(DateOnly)) return GraphValue.From(default(DateOnly));
        if (type == typeof(TimeOnly)) return GraphValue.From(default(TimeOnly));
        if (type == typeof(DateTime)) return GraphValue.FromLocalDateTime(default);
        if (type == typeof(DateTimeOffset)) return GraphValue.FromZonedDateTime(default);
        if (type == typeof(TimeSpan)) return GraphValue.FromDuration(default);
        if (type == typeof(ReadOnlyMemory<byte>)) return GraphValue.FromBytes(ReadOnlySpan<byte>.Empty);
        return GraphValue.From(string.Empty);
    }

    public static EvalValue FromClr(object? value, Type declaredType)
    {
        if (value is null) return EvalValue.Null(declaredType);
        var type = Nullable.GetUnderlyingType(declaredType) ?? declaredType;
        if (type.IsEnum)
        {
            var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
            return EvalValue.Present(GraphValue.From(text), declaredType);
        }

        if (type == typeof(bool)) return EvalValue.Present(GraphValue.From((bool)value), declaredType);
        if (type == typeof(sbyte)) return EvalValue.Present(GraphValue.From((long)(sbyte)value), declaredType);
        if (type == typeof(byte)) return EvalValue.Present(GraphValue.From((long)(byte)value), declaredType);
        if (type == typeof(short)) return EvalValue.Present(GraphValue.From((long)(short)value), declaredType);
        if (type == typeof(ushort)) return EvalValue.Present(GraphValue.From((long)(ushort)value), declaredType);
        if (type == typeof(int)) return EvalValue.Present(GraphValue.From((long)(int)value), declaredType);
        if (type == typeof(uint)) return EvalValue.Present(GraphValue.From((long)(uint)value), declaredType);
        if (type == typeof(long)) return EvalValue.Present(GraphValue.From((long)value), declaredType);
        if (type == typeof(ulong))
        {
            var unsigned = (ulong)value;
            if (unsigned > (ulong)long.MaxValue)
                throw new QueryTranslationException("BRAID-QUERY-012", "Query value exceeds the signed 64-bit graph integer range.");
            return EvalValue.Present(GraphValue.From((long)unsigned), declaredType);
        }

        if (type == typeof(float)) return EvalValue.Present(GraphValue.From((double)(float)value), declaredType);
        if (type == typeof(double)) return EvalValue.Present(GraphValue.From((double)value), declaredType);
        if (type == typeof(decimal)) return EvalValue.Present(GraphValue.From((decimal)value), declaredType);
        if (type == typeof(string)) return EvalValue.Present(GraphValue.From((string)value), declaredType);
        if (type == typeof(Guid)) return EvalValue.Present(GraphValue.From((Guid)value), declaredType);
        if (type == typeof(DateOnly)) return EvalValue.Present(GraphValue.From((DateOnly)value), declaredType);
        if (type == typeof(TimeOnly)) return EvalValue.Present(GraphValue.From((TimeOnly)value), declaredType);
        if (type == typeof(DateTime))
        {
            var dateTime = (DateTime)value;
            if (dateTime.Kind == DateTimeKind.Local)
                throw new QueryTranslationException("BRAID-QUERY-013", "DateTime query values with DateTimeKind.Local are not supported; use DateTimeOffset or Unspecified/Utc.");
            return EvalValue.Present(dateTime.Kind == DateTimeKind.Utc
                ? GraphValue.FromZonedDateTime(new DateTimeOffset(dateTime))
                : GraphValue.FromLocalDateTime(dateTime), declaredType);
        }

        if (type == typeof(DateTimeOffset)) return EvalValue.Present(GraphValue.FromZonedDateTime((DateTimeOffset)value), declaredType);
        if (type == typeof(TimeSpan)) return EvalValue.Present(GraphValue.FromDuration((TimeSpan)value), declaredType);
        if (type == typeof(byte[])) return EvalValue.Present(GraphValue.FromBytes((byte[])value), declaredType);
        if (type == typeof(ReadOnlyMemory<byte>)) return EvalValue.Present(GraphValue.FromBytes(((ReadOnlyMemory<byte>)value).Span), declaredType);
        throw new QueryTranslationException("BRAID-QUERY-014", $"Captured value of CLR type '{type.Name}' is not a supported query value.");
    }

    public static EvalValue[] FromEnumerable(IEnumerable source, Type elementType)
    {
        var values = new List<EvalValue>();
        foreach (var item in source)
        {
            var type = elementType == typeof(object) && item is not null ? item.GetType() : elementType;
            values.Add(FromClr(item, type));
        }

        return values.ToArray();
    }

    public static string ShapeTypeName(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        return underlying.Name;
    }

    public static EvalValue ConvertValue(EvalValue value, Type targetType)
    {
        if (value.IsNull) return EvalValue.Null(targetType);
        var target = Nullable.GetUnderlyingType(targetType) ?? targetType;
        if (target == typeof(bool))
        {
            if (value.Value.Kind != GraphValueKind.Boolean) throw new QueryTranslationException("BRAID-QUERY-011", "Cannot convert a non-Boolean value to Boolean.");
            return EvalValue.Present(value.Value, targetType);
        }

        if (target == typeof(string))
        {
            if (value.Value.Kind != GraphValueKind.String) throw new QueryTranslationException("BRAID-QUERY-011", "Only String-to-String conversion is supported.");
            return EvalValue.Present(value.Value, targetType);
        }

        if (target == typeof(Guid)) return CheckedKind(value, GraphValueKind.Uuid, targetType);
        if (target == typeof(DateOnly)) return CheckedKind(value, GraphValueKind.Date, targetType);
        if (target == typeof(TimeOnly)) return CheckedKind(value, GraphValueKind.LocalTime, targetType);
        if (target == typeof(DateTimeOffset)) return CheckedKind(value, GraphValueKind.ZonedDateTime, targetType);
        if (target == typeof(TimeSpan)) return CheckedKind(value, GraphValueKind.Duration, targetType);
        if (target == typeof(byte[])) return CheckedKind(value, GraphValueKind.Bytes, targetType);

        if (target == typeof(float) || target == typeof(double))
            return EvalValue.Present(GraphValue.From(ToDouble(value.Value)), targetType);
        if (target == typeof(decimal))
            return EvalValue.Present(GraphValue.From(ToDecimal(value.Value)), targetType);

        if (target == typeof(long)) return EvalValue.Present(GraphValue.From(ToInt64(value.Value)), targetType);
        if (target == typeof(int)) return EvalValue.Present(GraphValue.From((long)unchecked((int)ToInt64(value.Value))), targetType);
        if (target == typeof(short)) return EvalValue.Present(GraphValue.From((long)unchecked((short)ToInt64(value.Value))), targetType);
        if (target == typeof(sbyte)) return EvalValue.Present(GraphValue.From((long)unchecked((sbyte)ToInt64(value.Value))), targetType);
        if (target == typeof(byte)) return EvalValue.Present(GraphValue.From((long)unchecked((byte)ToInt64(value.Value))), targetType);
        if (target == typeof(ushort)) return EvalValue.Present(GraphValue.From((long)unchecked((ushort)ToInt64(value.Value))), targetType);
        if (target == typeof(uint)) return EvalValue.Present(GraphValue.From((long)unchecked((uint)ToInt64(value.Value))), targetType);
        if (target == typeof(ulong)) return EvalValue.Present(GraphValue.From(unchecked((long)unchecked((ulong)ToInt64(value.Value)))), targetType);
        throw new QueryTranslationException("BRAID-QUERY-011", $"Conversion to CLR type '{target.Name}' is not supported in query expressions.");
    }

    public static long ToInt64(GraphValue value)
    {
        return value.Kind switch
        {
            GraphValueKind.Integer => value.AsInt64(),
            GraphValueKind.Float => unchecked((long)value.AsDouble()),
            GraphValueKind.Decimal => unchecked((long)value.AsDecimal()),
            _ => throw new QueryTranslationException("BRAID-QUERY-011", "Numeric operation requires Integer, Float, or Decimal operands.")
        };
    }

    public static double ToDouble(GraphValue value)
    {
        return value.Kind switch
        {
            GraphValueKind.Integer => value.AsInt64(),
            GraphValueKind.Float => value.AsDouble(),
            GraphValueKind.Decimal => (double)value.AsDecimal(),
            _ => throw new QueryTranslationException("BRAID-QUERY-011", "Numeric operation requires Integer, Float, or Decimal operands.")
        };
    }

    public static decimal ToDecimal(GraphValue value)
    {
        return value.Kind switch
        {
            GraphValueKind.Integer => value.AsInt64(),
            GraphValueKind.Float => (decimal)value.AsDouble(),
            GraphValueKind.Decimal => value.AsDecimal(),
            _ => throw new QueryTranslationException("BRAID-QUERY-011", "Numeric operation requires Integer, Float, or Decimal operands.")
        };
    }

    public static bool IsIntegral(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type == typeof(sbyte) || type == typeof(byte) || type == typeof(short) || type == typeof(ushort)
            || type == typeof(int) || type == typeof(uint) || type == typeof(long) || type == typeof(ulong);
    }

    private static EvalValue CheckedKind(EvalValue value, GraphValueKind expected, Type targetType)
    {
        if (value.Value.Kind != expected)
            throw new QueryTranslationException("BRAID-QUERY-011", $"Cannot convert graph value kind '{value.Value.Kind}' to '{targetName(targetType)}'.");
        return EvalValue.Present(value.Value, targetType);
    }

    private static string targetName(Type type) => (Nullable.GetUnderlyingType(type) ?? type).Name;
}

internal sealed class QueryExpressionTranslator
{
    private const string SupportedForms =
        "Supported forms: mapped property access, captured values/constants, null/boolean/numeric/string/temporal values, == != < <= > >=, && || !, ?:, arithmetic + - * / %, string Contains/StartsWith/EndsWith (ordinal), string.IsNullOrEmpty, captured-list/property-list Contains, and nullable HasValue/Value. Use materialisation for arbitrary code.";

    private readonly ParameterBinding _binding;

    private QueryExpressionTranslator(ParameterBinding binding)
    {
        _binding = binding;
    }

    public static ValueNode TranslatePredicate(LambdaExpression lambda, ParameterBinding binding, string rootPath = "predicate")
    {
        ArgumentNullException.ThrowIfNull(lambda);
        ArgumentNullException.ThrowIfNull(binding);
        if (lambda.Parameters.Count != 1)
            throw new QueryTranslationException("BRAID-QUERY-010", $"Unsupported expression at {rootPath}: predicates must have exactly one parameter.");
        var parameter = lambda.Parameters[0];
        var expectedType = binding.IsRelationship ? binding.RelationshipType!.ClrType : binding.NodeType!.ClrType;
        if (parameter.Type != expectedType)
            throw new QueryTranslationException("BRAID-QUERY-010", $"Unsupported expression at {rootPath}: predicate parameter type must be '{expectedType.Name}'.");
        binding.Parameter = parameter;
        var bodyType = Nullable.GetUnderlyingType(lambda.Body.Type) ?? lambda.Body.Type;
        if (bodyType != typeof(bool))
            throw new QueryTranslationException("BRAID-QUERY-010", $"Unsupported expression at {rootPath}: predicate must return bool. {SupportedForms}");
        var translator = new QueryExpressionTranslator(binding);
        return translator.Translate(lambda.Body, rootPath);
    }

    public static ValueNode TranslateValueSelector(LambdaExpression lambda, ParameterBinding binding, string rootPath = "selector")
    {
        ArgumentNullException.ThrowIfNull(lambda);
        ArgumentNullException.ThrowIfNull(binding);
        if (lambda.Parameters.Count != 1)
            throw new QueryTranslationException("BRAID-QUERY-010", $"Unsupported expression at {rootPath}: selectors must have exactly one parameter.");
        var parameter = lambda.Parameters[0];
        var expectedType = binding.IsRelationship ? binding.RelationshipType!.ClrType : binding.NodeType!.ClrType;
        if (parameter.Type != expectedType)
            throw new QueryTranslationException("BRAID-QUERY-010", $"Unsupported expression at {rootPath}: selector parameter type must be '{expectedType.Name}'.");
        binding.Parameter = parameter;
        var translator = new QueryExpressionTranslator(binding);
        return translator.Translate(lambda.Body, rootPath);
    }

    private ValueNode Translate(Expression expression, string path)
    {
        switch (expression)
        {
            case ConstantExpression constant:
                return new ConstantValueNode(QueryValueConversions.FromClr(constant.Value, constant.Type), "c:" + QueryValueConversions.ShapeTypeName(constant.Type));
            case ParameterExpression parameter:
                if (_binding.Parameter is not null && ReferenceEquals(parameter, _binding.Parameter))
                    throw Unsupported(path, "the lambda parameter itself cannot be used as a scalar value");
                return Captured(parameter, path);
            case MemberExpression member:
                return TranslateMember(member, path);
            case UnaryExpression unary:
                return TranslateUnary(unary, path);
            case BinaryExpression binary:
                return TranslateBinary(binary, path);
            case ConditionalExpression conditional:
                return new ConditionalValueNode(
                    Translate(conditional.Test, path + ".Test"),
                    Translate(conditional.IfTrue, path + ".IfTrue"),
                    Translate(conditional.IfFalse, path + ".IfFalse"));
            case MethodCallExpression call:
                return TranslateMethodCall(call, path);
            default:
                if (!ReferencesParameter(expression)) return Captured(expression, path);
                throw Unsupported(path, $"expression node '{expression.NodeType}' is not supported");
        }
    }

    private ValueNode TranslateMember(MemberExpression member, string path)
    {
        if (!ReferencesParameter(member))
            return Captured(member, path);

        if (member.Expression is null)
            throw Unsupported(path, "static member access on a query parameter is not supported");

        var isNullable = Nullable.GetUnderlyingType(member.Expression.Type) is not null;
        if (isNullable && member.Member.Name == "HasValue")
            return new HasValueNode(Translate(member.Expression, path + ".Value"));
        if (isNullable && member.Member.Name == "Value")
            return new NullableValueNode(Translate(member.Expression, path + ".Value"));

        if (_binding.Parameter is null || !ReferenceEquals(member.Expression, _binding.Parameter))
            throw Unsupported(path, "nested or non-mapped member access is not supported");

        if (member.Member is not PropertyInfo property)
            throw Unsupported(path, "only mapped public properties can be accessed");

        if (!_binding.Properties.ByClrName.TryGetValue(property.Name, out var mapped))
            throw Unsupported(path, $"property '{property.Name}' is not a mapped graph property");

        return new PropertyValueNode(_binding.IsRelationship, mapped);
    }

    private ValueNode TranslateUnary(UnaryExpression unary, string path)
    {
        switch (unary.NodeType)
        {
            case ExpressionType.Convert:
            case ExpressionType.ConvertChecked:
                return TranslateConvert(unary.Operand, unary.Type, path);
            case ExpressionType.Not:
                return new NotNode(Translate(unary.Operand, path + ".Not"));
            case ExpressionType.Negate:
            case ExpressionType.NegateChecked:
                return new NegateNode(Translate(unary.Operand, path), unary.NodeType == ExpressionType.NegateChecked);
            case ExpressionType.UnaryPlus:
                return Translate(unary.Operand, path);
            case ExpressionType.Quote:
                throw Unsupported(path, "quoted expression trees are not supported");
            default:
                throw Unsupported(path, $"unary operator '{unary.NodeType}' is not supported");
        }
    }

    private ValueNode TranslateConvert(Expression operand, Type targetType, string path)
    {
        var sourceType = Nullable.GetUnderlyingType(operand.Type) ?? operand.Type;
        var targetUnderlying = Nullable.GetUnderlyingType(targetType) ?? targetType;
        if (sourceType.IsEnum && QueryValueConversions.IsIntegral(targetUnderlying))
            return new EnumNumericNode(Translate(operand, path), sourceType, targetType);
        if (targetUnderlying.IsEnum && QueryValueConversions.IsIntegral(sourceType))
            return Translate(operand, path);
        return new ConvertNode(Translate(operand, path), targetType);
    }

    private ValueNode TranslateBinary(BinaryExpression binary, string path)
    {
        switch (binary.NodeType)
        {
            case ExpressionType.AndAlso:
            case ExpressionType.OrElse:
                return new BoolBinaryNode(binary.NodeType, Translate(binary.Left, path + ".Left"), Translate(binary.Right, path + ".Right"));
            case ExpressionType.Equal:
            case ExpressionType.NotEqual:
            case ExpressionType.LessThan:
            case ExpressionType.LessThanOrEqual:
            case ExpressionType.GreaterThan:
            case ExpressionType.GreaterThanOrEqual:
                return new CompareNode(binary.NodeType, Translate(binary.Left, path + ".Left"), Translate(binary.Right, path + ".Right"));
            case ExpressionType.Add:
            case ExpressionType.Subtract:
            case ExpressionType.Multiply:
            case ExpressionType.Divide:
            case ExpressionType.Modulo:
                return new ArithmeticNode(binary.NodeType, Translate(binary.Left, path + ".Left"), Translate(binary.Right, path + ".Right"));
            case ExpressionType.Coalesce:
                return new CoalesceNode(Translate(binary.Left, path + ".Left"), Translate(binary.Right, path + ".Right"));
            default:
                throw Unsupported(path, $"binary operator '{binary.NodeType}' is not supported");
        }
    }

    private ValueNode TranslateMethodCall(MethodCallExpression call, string path)
    {
        if (call.Method.DeclaringType == typeof(string) && call.Method.Name == "IsNullOrEmpty" && call.Arguments.Count == 1)
            return new StringIsNullOrEmptyNode(Translate(call.Arguments[0], path + ".Argument"));

        if (call.Object is not null && call.Object.Type == typeof(string)
            && (call.Method.Name == "Contains" || call.Method.Name == "StartsWith" || call.Method.Name == "EndsWith"))
        {
            if (call.Arguments.Count == 2)
            {
                var comparison = EvaluateCaptured(call.Arguments[1], path + ".Comparison");
                if (comparison is not StringComparison.Ordinal)
                    throw Unsupported(path, $"only StringComparison.Ordinal is supported for string.{call.Method.Name}");
            }
            else if (call.Arguments.Count != 1)
            {
                throw Unsupported(path, $"string.{call.Method.Name} requires one string argument and optional StringComparison.Ordinal");
            }

            return new StringMethodNode(call.Method.Name, Translate(call.Object, path + ".Receiver"), Translate(call.Arguments[0], path + ".Argument"));
        }

        if (call.Method.Name == "Contains" && call.Arguments.Count == 2
            && (call.Method.DeclaringType == typeof(Enumerable) || call.Method.DeclaringType?.Name == "MemoryExtensions"))
            return TranslateContains(call.Arguments[0], call.Arguments[1], path);

        if (call.Object is not null && call.Method.Name == "Contains" && call.Arguments.Count == 1 && call.Object.Type != typeof(string))
        {
            var type = Nullable.GetUnderlyingType(call.Object.Type) ?? call.Object.Type;
            if (typeof(IEnumerable).IsAssignableFrom(type) || type == typeof(ReadOnlyMemory<byte>))
                return TranslateContains(call.Object, call.Arguments[0], path);
        }

        throw Unsupported(path, $"method '{call.Method.DeclaringType?.Name}.{call.Method.Name}' is not supported");
    }

    private ValueNode TranslateContains(Expression source, Expression item, string path)
    {
        var itemNode = Translate(item, path + ".Item");
        if (ReferencesParameter(source))
            return new PropertyListContainsNode(Translate(source, path + ".Source"), itemNode);

        var captured = EvaluateCaptured(source, path + ".Source");
        if (captured is null) throw Unsupported(path, "captured collection is null");
        if (captured is ReadOnlyMemory<byte> memory)
        {
            var values = new List<EvalValue>();
            foreach (var value in memory.ToArray()) values.Add(EvalValue.Present(GraphValue.From((long)value), typeof(byte)));
            return new CapturedListContainsNode(values.ToArray(), itemNode);
        }

        if (captured is not IEnumerable enumerable)
            throw Unsupported(path, "Contains source must be a captured collection or a mapped list property");
        var elementType = GetElementType(source.Type, enumerable);
        return new CapturedListContainsNode(QueryValueConversions.FromEnumerable(enumerable, elementType), itemNode);
    }

    private static ConstantValueNode Captured(Expression expression, string path)
    {
        var value = EvaluateCaptured(expression, path);
        return new ConstantValueNode(QueryValueConversions.FromClr(value, expression.Type), "p:" + QueryValueConversions.ShapeTypeName(expression.Type));
    }

    private bool ReferencesParameter(Expression expression)
    {
        var visitor = new ParameterFinder(_binding.Parameter);
        visitor.Visit(expression);
        return visitor.Found;
    }

    private static object? EvaluateCaptured(Expression expression, string path)
    {
        switch (expression)
        {
            case ConstantExpression constant:
                return constant.Value;
            case MemberExpression member:
                var target = member.Expression is null ? null : EvaluateCaptured(member.Expression, path + ".Target");
                return member.Member switch
                {
                    FieldInfo field => field.GetValue(target),
                    PropertyInfo property => property.GetValue(target),
                    _ => throw Unsupported(path, "captured member must be a field or property")
                };
            case UnaryExpression unary when unary.NodeType is ExpressionType.Convert or ExpressionType.ConvertChecked:
                var converted = EvaluateCaptured(unary.Operand, path + ".Operand");
                if (converted is null) return null;
                var targetType = Nullable.GetUnderlyingType(unary.Type) ?? unary.Type;
                if (targetType.IsInstanceOfType(converted)) return converted;
                if (targetType.IsEnum) return Enum.ToObject(targetType, converted);
                if (unary.Operand.Type.IsEnum && QueryValueConversions.IsIntegral(targetType)) return Convert.ChangeType(converted, targetType, CultureInfo.InvariantCulture);
                if (converted is IConvertible && typeof(IConvertible).IsAssignableFrom(targetType))
                    return Convert.ChangeType(converted, targetType, CultureInfo.InvariantCulture);
                return converted;
            case NewArrayExpression array when array.NodeType == ExpressionType.NewArrayInit:
                var result = new object?[array.Expressions.Count];
                for (var i = 0; i < array.Expressions.Count; i++)
                    result[i] = EvaluateCaptured(array.Expressions[i], path + $"[{i}]");
                return result;
            case NewExpression creation when creation.Constructor is not null && creation.Arguments.Count == creation.Constructor.GetParameters().Length:
                var arguments = new object?[creation.Arguments.Count];
                for (var i = 0; i < arguments.Length; i++) arguments[i] = EvaluateCaptured(creation.Arguments[i], path + $".Arg{i}");
                return creation.Constructor.Invoke(arguments);
            case MethodCallExpression call when (call.Type.IsByRefLike || call.Method.DeclaringType?.Name == "MemoryExtensions")
                && (call.Method.Name == "AsSpan" || call.Type.IsByRefLike) && call.Arguments.Count >= 1:
                return EvaluateCaptured(call.Arguments[0], path + ".Source");
            default:
                throw Unsupported(path, $"captured value must be a constant, variable/closure, field/property, array, or simple constructor call (found {expression.NodeType} of {expression.GetType().Name} typed {expression.Type.Name})");
        }
    }

    private static Type GetElementType(Type sourceType, IEnumerable enumerable)
    {
        if (sourceType.IsArray) return sourceType.GetElementType()!;
        if (sourceType.IsGenericType) return sourceType.GetGenericArguments()[0];
        foreach (var item in enumerable)
        {
            if (item is not null) return item.GetType();
        }

        return typeof(object);
    }

    private static QueryTranslationException Unsupported(string path, string reason)
        => new("BRAID-QUERY-010", $"Unsupported expression at {path}: {reason}. {SupportedForms}");

    private sealed class ParameterFinder : ExpressionVisitor
    {
        private readonly ParameterExpression? _parameter;

        public ParameterFinder(ParameterExpression? parameter) => _parameter = parameter;

        public bool Found { get; private set; }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (_parameter is not null && ReferenceEquals(node, _parameter)) Found = true;
            return node;
        }
    }
}
