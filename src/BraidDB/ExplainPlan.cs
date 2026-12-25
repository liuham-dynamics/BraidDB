using System.Collections.ObjectModel;

namespace BraidDB;

/// <summary>One structured operator in an <see cref="ExplainPlan"/>.</summary>
public sealed class ExplainOperator
{
    internal ExplainOperator(
        string kind,
        string detail,
        string? indexName,
        long? estimatedRows,
        IReadOnlyList<ExplainOperator>? children = null)
    {
        Kind = kind;
        Detail = detail;
        IndexName = indexName;
        EstimatedRows = estimatedRows;
        Children = children is null || children.Count == 0
            ? ReadOnlyCollection<ExplainOperator>.Empty
            : new ReadOnlyCollection<ExplainOperator>(children.ToArray());
    }

    /// <summary>Gets the stable operator kind (for example NodeByKey, NodeLabelScan, Expand, Filter, Sort, Limit, Project).</summary>
    public string Kind { get; }

    /// <summary>Gets human-readable operator detail (property/type names, bounds, predicate shapes; never raw values).</summary>
    public string Detail { get; }

    /// <summary>Gets the index used by this operator, or null when no index applies.</summary>
    public string? IndexName { get; }

    /// <summary>Gets the estimated row count, or null when not applicable.</summary>
    public long? EstimatedRows { get; }

    /// <summary>Gets nested child operators (pipeline inputs), or an empty list.</summary>
    public IReadOnlyList<ExplainOperator> Children { get; }
}

/// <summary>Structured and textual explanation of the selected query plan.</summary>
public sealed class ExplainPlan
{
    private readonly ReadOnlyCollection<ExplainOperator> _operators;

    internal ExplainPlan(IReadOnlyList<ExplainOperator> operators, string text, string cacheKey)
    {
        _operators = new ReadOnlyCollection<ExplainOperator>(operators.ToArray());
        Text = text;
        CacheKey = cacheKey;
    }

    /// <summary>Gets the top-level selected plan operator.</summary>
    public ExplainOperator Root => _operators.Count > 0 ? _operators[0] : new ExplainOperator("Empty", string.Empty, null, 0);

    /// <summary>Gets the top-level operator list (single root for v1.0 plans).</summary>
    public IReadOnlyList<ExplainOperator> Operators => _operators;

    /// <summary>Gets the stable multi-line textual plan.</summary>
    public string Text { get; }

    /// <summary>
    /// Gets the plan-cache key derived from expression shapes, model fingerprint, and traversal bounds — never from
    /// captured variable values.
    /// </summary>
    public string CacheKey { get; }

    /// <inheritdoc />
    public override string ToString() => Text;
}
