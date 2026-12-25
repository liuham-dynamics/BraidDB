using System.Linq.Expressions;
using BraidDB.Model;
using BraidDB.Values;

namespace BraidDB.Internal.Query;

internal enum IndexSeekKind
{
    Equality,
    Range,
    Prefix,
    CompositePrefix
}

/// <summary>Planner-selected node property or composite index seek with optional residual filter.</summary>
internal sealed class IndexSeekMatch
{
    public required NodeTypeRuntime SourceType { get; init; }
    public required int ConstraintId { get; init; }
    public required string IndexName { get; init; }
    public required IndexSeekKind Kind { get; init; }
    public required bool HasLower { get; init; }
    public required IndexTuple Lower { get; init; }
    public required bool LowerInclusive { get; init; }
    public required bool HasUpper { get; init; }
    public required IndexTuple Upper { get; init; }
    public required bool UpperInclusive { get; init; }
    public required bool Exact { get; init; }

    public NodeId[] Execute(GraphSnapshot view)
        => view.GetNodeIdsByIndex(SourceType.PrimaryLabelId, ConstraintId, HasLower, Lower, LowerInclusive, HasUpper, Upper, UpperInclusive);

    public long EstimateRows(GraphSnapshot view) => Execute(view).LongLength;

    public string Detail => Kind switch
    {
        IndexSeekKind.Equality => $"node type '{SourceType.Label}' property index '{IndexName}' equality",
        IndexSeekKind.Prefix => $"node type '{SourceType.Label}' property index '{IndexName}' prefix",
        IndexSeekKind.Range => $"node type '{SourceType.Label}' property index '{IndexName}' range",
        _ => $"node type '{SourceType.Label}' composite index '{IndexName}' leftmost-prefix"
    };
}

/// <summary>
/// Extracts an indexable node-property/composite seek from a translated predicate. Only conjunctive atoms are
/// considered; OR/NOT/arithmetic predicates keep the label/index scan and residual Filter, so index summaries are
/// always a superset refined by the original predicate evaluation.
/// </summary>
internal static class PropertyIndexAnalyzer
{
    private sealed class Constraint
    {
        public bool HasEquality { get; private set; }
        public GraphValue Equality { get; private set; }
        public bool HasLower { get; private set; }
        public GraphValue Lower { get; private set; }
        public bool LowerInclusive { get; private set; }
        public bool HasUpper { get; private set; }
        public GraphValue Upper { get; private set; }
        public bool UpperInclusive { get; private set; }
        public bool HasPrefix { get; private set; }
        public bool HasExplicitRange { get; private set; }
        public bool Contradiction { get; private set; }

        public void SetEquality(GraphValue value)
        {
            if (HasEquality)
            {
                if (Equality.CompareTo(value) != 0) Contradiction = true;
                return;
            }

            HasEquality = true;
            Equality = value;
            MergeLower(value, inclusive: true);
            MergeUpper(value, inclusive: true);
        }

        public void AddPrefix(string prefix)
        {
            HasPrefix = true;
            MergeLower(GraphValue.From(prefix), inclusive: true);
            var next = NextPrefix(prefix);
            if (next is not null) MergeUpper(GraphValue.From(next), inclusive: false);
        }

        public void AddRange(ExpressionType op, GraphValue value)
        {
            HasExplicitRange = true;
            switch (op)
            {
                case ExpressionType.GreaterThan:
                    MergeLower(value, inclusive: false);
                    break;
                case ExpressionType.GreaterThanOrEqual:
                    MergeLower(value, inclusive: true);
                    break;
                case ExpressionType.LessThan:
                    MergeUpper(value, inclusive: false);
                    break;
                case ExpressionType.LessThanOrEqual:
                    MergeUpper(value, inclusive: true);
                    break;
            }
        }

        public void MergeLower(GraphValue value, bool inclusive)
        {
            if (!HasLower)
            {
                HasLower = true;
                Lower = value;
                LowerInclusive = inclusive;
                return;
            }

            var comparison = value.CompareTo(Lower);
            if (comparison > 0 || (comparison == 0 && !inclusive))
            {
                Lower = value;
                LowerInclusive = inclusive;
            }
        }

        public void MergeUpper(GraphValue value, bool inclusive)
        {
            if (!HasUpper)
            {
                HasUpper = true;
                Upper = value;
                UpperInclusive = inclusive;
                return;
            }

            var comparison = value.CompareTo(Upper);
            if (comparison < 0 || (comparison == 0 && !inclusive))
            {
                Upper = value;
                UpperInclusive = inclusive;
            }
        }

        public bool TryBuildSingle(out bool hasLower, out IndexTuple lower, out bool lowerInclusive, out bool hasUpper, out IndexTuple upper, out bool upperInclusive, out IndexSeekKind kind)
        {
            hasLower = HasLower;
            lower = HasLower ? new IndexTuple(Lower) : default;
            lowerInclusive = LowerInclusive;
            hasUpper = HasUpper;
            upper = HasUpper ? new IndexTuple(Upper) : default;
            upperInclusive = UpperInclusive;
            if (HasEquality)
            {
                kind = IndexSeekKind.Equality;
                return true;
            }

            if (HasPrefix && !HasExplicitRange)
            {
                kind = IndexSeekKind.Prefix;
                return true;
            }

            kind = IndexSeekKind.Range;
            return HasLower || HasUpper;
        }

        private static string? NextPrefix(string prefix)
        {
            if (prefix.Length == 0) return null;
            var chars = prefix.ToCharArray();
            for (var i = chars.Length - 1; i >= 0; i--)
            {
                if (chars[i] == char.MaxValue) continue;
                chars[i]++;
                return new string(chars, 0, i + 1);
            }

            return null;
        }
    }

    public static IndexSeekMatch? Find(ValueNode predicate, NodeTypeRuntime sourceType)
    {
        var constraints = new Dictionary<int, Constraint>();
        Collect(predicate, sourceType, constraints);
        if (constraints.Count == 0) return null;
        var singleAtom = predicate is CompareNode or StringMethodNode;
        IndexSeekMatch? best = null;
        var bestScore = -1;

        foreach (var property in sourceType.Properties.Properties)
        {
            if (!property.Indexed) continue;
            if (!constraints.TryGetValue(property.Id, out var constraint) || constraint.Contradiction) continue;
            if (!constraint.TryBuildSingle(out var hasLower, out var lower, out var lowerInclusive, out var hasUpper, out var upper, out var upperInclusive, out var kind))
                continue;
            var score = kind switch
            {
                IndexSeekKind.Equality => 30,
                IndexSeekKind.Prefix => 25,
                _ => 15
            };
            if (score <= bestScore) continue;
            bestScore = score;
            best = new IndexSeekMatch
            {
                SourceType = sourceType,
                ConstraintId = property.Id,
                IndexName = "ix_" + sourceType.Label + "_" + property.Name,
                Kind = kind,
                HasLower = hasLower,
                Lower = lower,
                LowerInclusive = lowerInclusive,
                HasUpper = hasUpper,
                Upper = upper,
                UpperInclusive = upperInclusive,
                Exact = singleAtom
            };
        }

        var indexes = sourceType.Definition.Indexes;
        for (var indexOrdinal = 0; indexOrdinal < indexes.Count; indexOrdinal++)
        {
            var index = indexes[indexOrdinal];
            if (index.PropertyNames.Count == 0) continue;
            var propertyIds = new int[index.PropertyNames.Count];
            var resolved = true;
            for (var i = 0; i < propertyIds.Length; i++)
            {
                if (!sourceType.Properties.ByName.TryGetValue(index.PropertyNames[i], out propertyIds[i]))
                {
                    resolved = false;
                    break;
                }
            }

            if (!resolved) continue;
            var prefixValues = new GraphValue[propertyIds.Length];
            var prefixLength = 0;
            while (prefixLength < propertyIds.Length
                && constraints.TryGetValue(propertyIds[prefixLength], out var constraint)
                && constraint.HasEquality
                && !constraint.Contradiction)
            {
                prefixValues[prefixLength] = constraint.Equality;
                prefixLength++;
            }

            if (prefixLength == 0) continue;
            var score = 10 + prefixLength;
            if (score <= bestScore) continue;
            var lowerValues = new GraphValue[propertyIds.Length];
            var upperValues = new GraphValue[propertyIds.Length];
            for (var i = 0; i < propertyIds.Length; i++)
            {
                lowerValues[i] = i < prefixLength ? prefixValues[i] : default;
                upperValues[i] = i < prefixLength ? prefixValues[i] : GraphValue.IndexMaximumSentinel;
            }

            bestScore = score;
            best = new IndexSeekMatch
            {
                SourceType = sourceType,
                ConstraintId = -(indexOrdinal + 1),
                IndexName = index.Name,
                Kind = IndexSeekKind.CompositePrefix,
                HasLower = true,
                Lower = new IndexTuple(lowerValues),
                LowerInclusive = true,
                HasUpper = true,
                Upper = new IndexTuple(upperValues),
                UpperInclusive = true,
                Exact = false
            };
        }

        return best;
    }

    private static void Collect(ValueNode node, NodeTypeRuntime sourceType, Dictionary<int, Constraint> constraints)
    {
        if (node is BoolBinaryNode { Operator: ExpressionType.AndAlso } conjunction)
        {
            Collect(conjunction.Left, sourceType, constraints);
            Collect(conjunction.Right, sourceType, constraints);
            return;
        }

        if (node is CompareNode compare)
        {
            CollectCompare(compare, sourceType, constraints);
            return;
        }

        if (node is StringMethodNode { Method: "StartsWith" } startsWith)
            CollectStartsWith(startsWith, sourceType, constraints);
    }

    private static bool TryGetConstant(ValueNode node, out EvalValue value)
    {
        switch (node)
        {
            case ConstantValueNode constant:
                value = constant.Value;
                return true;
            case NullableValueNode nullable:
                return TryGetConstant(nullable.Inner, out value);
            case ConvertNode convert when TryGetConstant(convert.Inner, out var inner):
                value = inner.IsNull ? EvalValue.Null(convert.TargetType) : convert.Evaluate(default);
                return true;
            default:
                value = default;
                return false;
        }
    }

    private static void CollectCompare(CompareNode compare, NodeTypeRuntime sourceType, Dictionary<int, Constraint> constraints)
    {
        if (compare.Operator == ExpressionType.NotEqual) return;
        PropertyValueNode? propertyNode = null;
        EvalValue constantValue = default;
        var op = compare.Operator;
        if (compare.Left is PropertyValueNode leftProperty && TryGetConstant(compare.Right, out var rightConstant) && !rightConstant.IsNull)
        {
            propertyNode = leftProperty;
            constantValue = rightConstant;
        }
        else if (compare.Right is PropertyValueNode rightProperty && TryGetConstant(compare.Left, out var leftConstant) && !leftConstant.IsNull)
        {
            propertyNode = rightProperty;
            constantValue = leftConstant;
            op = Flip(op);
        }

        if (propertyNode is null || propertyNode.IsRelationship) return;
        if (!sourceType.Properties.ById.ContainsKey(propertyNode.Property.Id)) return;
        if (op is not (ExpressionType.Equal or ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual
            or ExpressionType.LessThan or ExpressionType.LessThanOrEqual))
            return;
        var value = constantValue.Value;
        if (!constraints.TryGetValue(propertyNode.Property.Id, out var constraint))
        {
            constraint = new Constraint();
            constraints.Add(propertyNode.Property.Id, constraint);
        }

        if (op == ExpressionType.Equal) constraint.SetEquality(value);
        else constraint.AddRange(op, value);
    }

    private static void CollectStartsWith(StringMethodNode startsWith, NodeTypeRuntime sourceType, Dictionary<int, Constraint> constraints)
    {
        if (startsWith.Receiver is not PropertyValueNode propertyNode || propertyNode.IsRelationship) return;
        if (!TryGetConstant(startsWith.Argument, out var constant) || constant.IsNull || constant.Value.Kind != GraphValueKind.String) return;
        if (!sourceType.Properties.ById.ContainsKey(propertyNode.Property.Id)) return;
        if (!constraints.TryGetValue(propertyNode.Property.Id, out var constraint))
        {
            constraint = new Constraint();
            constraints.Add(propertyNode.Property.Id, constraint);
        }

        constraint.AddPrefix(constant.Value.AsString());
    }

    private static ExpressionType Flip(ExpressionType op) => op switch
    {
        ExpressionType.LessThan => ExpressionType.GreaterThan,
        ExpressionType.LessThanOrEqual => ExpressionType.GreaterThanOrEqual,
        ExpressionType.GreaterThan => ExpressionType.LessThan,
        ExpressionType.GreaterThanOrEqual => ExpressionType.LessThanOrEqual,
        _ => op
    };
}
