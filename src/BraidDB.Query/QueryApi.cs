using System.Collections;
using System.Globalization;
using BraidDB.Values;

namespace BraidDB.Query;

/// <summary>Thrown when query text has a lexical or grammatical error.</summary>
public sealed class QuerySyntaxException : BraidException
{
    /// <summary>Initializes a syntax error with stable BraidDB.Query code and character position.</summary>
    /// <param name="code">Stable error code.</param>
    /// <param name="message">Human-readable diagnostic.</param>
    /// <param name="position">Zero-based character offset in the query text.</param>
    public QuerySyntaxException(string code, string message, int position)
        : base(code, $"Query syntax error at position {position}: {message}")
    {
        Position = position;
    }

    /// <summary>Gets the zero-based character offset where parsing failed.</summary>
    public int Position { get; }
}

/// <summary>Thrown when a parsed text query cannot be bound or evaluated under the database model/schema.</summary>
public sealed class QueryBindException : BraidException
{
    /// <summary>Initializes a bind error with a stable BraidDB.Query code.</summary>
    /// <param name="code">Stable error code.</param>
    /// <param name="message">Human-readable diagnostic.</param>
    public QueryBindException(string code, string message)
        : base(code, message)
    {
    }
}

/// <summary>Execution, parameter, and resource limits for an optional text query.</summary>
public sealed class QueryExecutionOptions
{
    /// <summary>Gets the named parameter values (<c>$name</c>). Defaults to no parameters.</summary>
    public object? Parameters { get; init; }

    /// <summary>Gets the maximum query text length in characters. Defaults to 65,536.</summary>
    public int MaxQueryLength { get; init; } = 64 * 1024;

    /// <summary>Gets the maximum lexer token count. Defaults to 8,192.</summary>
    public int MaxTokens { get; init; } = 8_192;

    /// <summary>Gets the maximum parser expression/pattern nesting depth. Defaults to 64.</summary>
    public int MaxAstDepth { get; init; } = 64;

    /// <summary>Gets the maximum pattern count in one statement. Defaults to 64.</summary>
    public int MaxPatterns { get; init; } = 64;

    /// <summary>Gets the maximum materialized result row count. Defaults to 100,000.</summary>
    public int MaxRows { get; init; } = 100_000;

    /// <summary>Gets the maximum intermediate match/expansion row count held while executing a query. Defaults to 1,000,000.</summary>
    /// <remarks>Separate from <see cref="MaxRows"/> so aggregations such as <c>RETURN count(*)</c> can summarize more matches than the final result cap.</remarks>
    public int MaxIntermediateRows { get; init; } = 1_000_000;

    /// <summary>Gets the maximum variable expansion depth for text queries. Defaults to 16.</summary>
    public int MaxExpansionDepth { get; init; } = 16;

    /// <summary>Gets the maximum shortest-path result cap. Defaults to 1,000.</summary>
    public int MaxPathResults { get; init; } = 1_000;

    /// <summary>Gets the optional time budget enforced with <see cref="QueryTimeoutException"/>.</summary>
    public TimeSpan? Timeout { get; init; }

    internal void Validate()
    {
        if (MaxQueryLength < 1) throw new QueryLimitException("BRAID-QUERY-102", "MaxQueryLength must be at least 1.");
        if (MaxTokens < 1) throw new QueryLimitException("BRAID-QUERY-102", "MaxTokens must be at least 1.");
        if (MaxAstDepth < 1) throw new QueryLimitException("BRAID-QUERY-102", "MaxAstDepth must be at least 1.");
        if (MaxPatterns < 1) throw new QueryLimitException("BRAID-QUERY-102", "MaxPatterns must be at least 1.");
        if (MaxRows < 1) throw new QueryLimitException("BRAID-QUERY-022", "MaxRows must be at least 1.");
        if (MaxIntermediateRows < 1) throw new QueryLimitException("BRAID-QUERY-022", "MaxIntermediateRows must be at least 1.");
        if (MaxExpansionDepth < 1) throw new QueryLimitException("BRAID-QUERY-020", "MaxExpansionDepth must be at least 1.");
        if (MaxPathResults < 1) throw new QueryLimitException("BRAID-QUERY-022", "MaxPathResults must be at least 1.");
    }
}

/// <summary>Opaque read-only snapshot of a matched graph node returned by a text query.</summary>
public sealed class QueryNode
{
    internal QueryNode(long id, IReadOnlyList<string> labels, IReadOnlyDictionary<string, object?> properties)
    {
        Id = id.ToString(CultureInfo.InvariantCulture);
        Labels = labels;
        Properties = properties;
    }

    /// <summary>Gets the opaque string node identity.</summary>
    public string Id { get; }

    /// <summary>Gets the node labels in ordinal order.</summary>
    public IReadOnlyList<string> Labels { get; }

    /// <summary>Gets the node's present graph properties as CLR scalar/list values.</summary>
    public IReadOnlyDictionary<string, object?> Properties { get; }
}

/// <summary>Opaque read-only snapshot of a matched graph relationship returned by a text query.</summary>
public sealed class QueryRelationship
{
    internal QueryRelationship(long id, string type, long sourceId, long targetId, IReadOnlyDictionary<string, object?> properties)
    {
        Id = id.ToString(CultureInfo.InvariantCulture);
        Type = type;
        SourceId = sourceId.ToString(CultureInfo.InvariantCulture);
        TargetId = targetId.ToString(CultureInfo.InvariantCulture);
        Properties = properties;
    }

    /// <summary>Gets the opaque string relationship identity.</summary>
    public string Id { get; }

    /// <summary>Gets the relationship type name.</summary>
    public string Type { get; }

    /// <summary>Gets the opaque source node identity.</summary>
    public string SourceId { get; }

    /// <summary>Gets the opaque target node identity.</summary>
    public string TargetId { get; }

    /// <summary>Gets the relationship's present graph properties as CLR scalar/list values.</summary>
    public IReadOnlyDictionary<string, object?> Properties { get; }
}

/// <summary>Immutable path snapshot returned by path expressions/functions.</summary>
public sealed class QueryPath
{
    internal QueryPath(IReadOnlyList<QueryNode> nodes, IReadOnlyList<QueryRelationship> relationships)
    {
        Nodes = nodes;
        Relationships = relationships;
    }

    /// <summary>Gets the path nodes in order.</summary>
    public IReadOnlyList<QueryNode> Nodes { get; }

    /// <summary>Gets the path relationships in order.</summary>
    public IReadOnlyList<QueryRelationship> Relationships { get; }

    /// <summary>Gets the relationship/hop count of the path.</summary>
    public int Length => Relationships.Count;
}

/// <summary>One projected result row of a text query with ordered columns and typed accessors.</summary>
public sealed class GraphRow : IReadOnlyDictionary<string, object?>
{
    private readonly IReadOnlyDictionary<string, object?> _values;

    internal GraphRow(IReadOnlyList<string> columns, IReadOnlyDictionary<string, object?> values)
    {
        Columns = columns;
        _values = values;
    }

    /// <summary>Gets the ordered result column names.</summary>
    public IReadOnlyList<string> Columns { get; }

    /// <summary>Gets a column value as a CLR scalar, list, entity, path, or null (absent/unmatched).</summary>
    /// <param name="column">Column alias or expression text.</param>
    public object? GetValue(string column) => _values.TryGetValue(column, out var value) ? value : null;

    /// <summary>Gets a column converted to <typeparamref name="T"/>; returns default for absent/null columns.</summary>
    /// <typeparam name="T">Requested CLR type (nullable/reference types return default for null).</typeparam>
    /// <param name="column">Column alias.</param>
    /// <exception cref="QueryBindException">The column is missing or cannot be converted.</exception>
    public T Get<T>(string column)
    {
        if (!_values.TryGetValue(column, out var value)) throw new QueryBindException("BRAID-QUERY-120", $"Result column '{column}' does not exist.");
        if (value is null) return default!;
        if (value is T typed) return typed;
        var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        if (value is QueryNode && typeof(T).IsAssignableFrom(typeof(QueryNode))) return (T)value;
        if (value is QueryRelationship && typeof(T).IsAssignableFrom(typeof(QueryRelationship))) return (T)value;
        if (value is QueryPath && typeof(T).IsAssignableFrom(typeof(QueryPath))) return (T)value;
        try
        {
            if (value is GraphValue graph) value = GraphValueConvert.ToClr(graph);
            if (target == typeof(string)) return (T)(object)Convert.ToString(value, CultureInfo.InvariantCulture)!;
            if (target == typeof(long)) return (T)(object)Convert.ToInt64(value, CultureInfo.InvariantCulture);
            if (target == typeof(int)) return (T)(object)Convert.ToInt32(value, CultureInfo.InvariantCulture);
            if (target == typeof(double)) return (T)(object)Convert.ToDouble(value, CultureInfo.InvariantCulture);
            if (target == typeof(float)) return (T)(object)Convert.ToSingle(value, CultureInfo.InvariantCulture);
            if (target == typeof(decimal)) return (T)(object)Convert.ToDecimal(value, CultureInfo.InvariantCulture);
            if (target == typeof(bool)) return (T)(object)Convert.ToBoolean(value, CultureInfo.InvariantCulture);
            if (target == typeof(Guid))
            {
                if (value is Guid guid) return (T)(object)guid;
                return (T)(object)Guid.Parse(Convert.ToString(value, CultureInfo.InvariantCulture)!);
            }

            if (target.IsEnum) return (T)Enum.Parse(target, Convert.ToString(value, CultureInfo.InvariantCulture)!, ignoreCase: false);
            return (T)value!;
        }
        catch (Exception ex) when (ex is InvalidCastException or FormatException or OverflowException)
        {
            throw new QueryBindException("BRAID-QUERY-121", $"Column '{column}' cannot be converted to {typeof(T).Name}.");
        }
    }

    /// <summary>Attempts to read a column.</summary>
    /// <param name="column">Column alias.</param>
    /// <param name="value">The raw CLR value.</param>
    public bool TryGetValue(string column, out object? value) => _values.TryGetValue(column, out value);

    /// <inheritdoc />
    public object? this[string key] => _values[key];

    /// <inheritdoc />
    public IEnumerable<string> Keys => Columns;

    /// <inheritdoc />
    public IEnumerable<object?> Values => Columns.Select(column => _values[column]);

    /// <inheritdoc />
    public int Count => Columns.Count;

    /// <inheritdoc />
    public bool ContainsKey(string key) => _values.ContainsKey(key);

    /// <inheritdoc />
    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        => Columns.Select(column => new KeyValuePair<string, object?>(column, _values[column])).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>Mutation counters returned by a text data-modification statement.</summary>
public sealed class QuerySummary
{
    /// <summary>Gets the number of created nodes.</summary>
    public long NodesCreated { get; internal set; }

    /// <summary>Gets the number of created relationships.</summary>
    public long RelationshipsCreated { get; internal set; }

    /// <summary>Gets the number of properties set.</summary>
    public long PropertiesSet { get; internal set; }

    /// <summary>Gets the number of properties removed.</summary>
    public long PropertiesRemoved { get; internal set; }

    /// <summary>Gets the number of node labels added.</summary>
    public long LabelsAdded { get; internal set; }

    /// <summary>Gets the number of node labels removed.</summary>
    public long LabelsRemoved { get; internal set; }

    /// <summary>Gets the number of deleted nodes.</summary>
    public long NodesDeleted { get; internal set; }

    /// <summary>Gets the number of deleted relationships (explicit or detached).</summary>
    public long RelationshipsDeleted { get; internal set; }
}

/// <summary>Materialized result of one optional text query statement; enumerable and disposable.</summary>
public sealed class QueryResult : IAsyncDisposable, IAsyncEnumerable<GraphRow>
{
    internal QueryResult(IReadOnlyList<string> columns, IReadOnlyList<GraphRow> rows, QuerySummary summary, bool isWrite, IReadOnlyList<IReadOnlyDictionary<string, QVal>>? rawRows = null)
    {
        Columns = columns;
        Rows = rows;
        Summary = summary;
        IsWrite = isWrite;
        RawRows = rawRows ?? [];
    }

    /// <summary>Gets the ordered result column names.</summary>
    public IReadOnlyList<string> Columns { get; }

    /// <summary>Gets all materialized rows in deterministic order.</summary>
    public IReadOnlyList<GraphRow> Rows { get; }

    /// <summary>Gets mutation counters (all zero for read-only statements without DML).</summary>
    public QuerySummary Summary { get; }

    /// <summary>Gets whether the statement was classified as a write.</summary>
    public bool IsWrite { get; }

    internal IReadOnlyList<IReadOnlyDictionary<string, QVal>> RawRows { get; }

    /// <inheritdoc />
    public async IAsyncEnumerator<GraphRow> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        foreach (var row in Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return row;
            await Task.CompletedTask.ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => default;
}

internal static class GraphValueConvert
{
    public static object? ToClr(GraphValue value)
    {
        return value.Kind switch
        {
            GraphValueKind.Boolean => value.AsBoolean(),
            GraphValueKind.Integer => value.AsInt64(),
            GraphValueKind.Float => value.AsDouble(),
            GraphValueKind.Decimal => value.AsDecimal(),
            GraphValueKind.String => value.AsString(),
            GraphValueKind.Uuid => value.AsUuid(),
            GraphValueKind.Bytes => value.AsBytes().ToArray(),
            GraphValueKind.Date => value.AsDate(),
            GraphValueKind.LocalTime => value.AsLocalTime(),
            GraphValueKind.LocalDateTime => value.AsLocalDateTime(),
            GraphValueKind.ZonedDateTime => value.AsZonedDateTime(),
            GraphValueKind.Duration => value.AsDuration(),
            GraphValueKind.List => value.AsList().Select(ToClr).ToArray(),
            _ => null
        };
    }
}

