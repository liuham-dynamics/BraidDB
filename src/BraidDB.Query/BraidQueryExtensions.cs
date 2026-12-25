using BraidDB.Internal;

#pragma warning disable RS0026 // Pre-v1.0 unshipped API: dynamic and typed overloads intentionally expose optional parameters for ergonomic calls.

namespace BraidDB.Query;

/// <summary>Entry points for the optional text query surface over <see cref="BraidDatabase"/> and sessions.</summary>
public static class BraidQueryExtensions
{
    /// <summary>Executes a text query and materialises the single result column as mapped POCO entities, typed handles, or scalar values.</summary>
    /// <typeparam name="TResult">Mapped node/relationship POCO, <see cref="GraphRow"/>, <see cref="QueryNode"/>, <see cref="QueryRelationship"/>, <see cref="QueryPath"/>, or scalar type.</typeparam>
    /// <param name="database">Target database.</param>
    /// <param name="query">Text query returning one column for mapped/scalar results.</param>
    /// <param name="parameters">Optional named parameters.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static async ValueTask<IReadOnlyList<TResult>> QueryAsync<TResult>(
        this BraidDatabase database,
        string query,
        object? parameters = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        var result = await QueryAsync(database, query, parameters, cancellationToken).ConfigureAwait(false);
        return MaterializeTyped<TResult>(result, database.Runtime);
    }

    /// <summary>Executes a text query and materialises the single result column as typed results without parameters.</summary>
    /// <typeparam name="TResult">Result element type.</typeparam>
    /// <param name="database">Target database.</param>
    /// <param name="query">Text query.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static ValueTask<IReadOnlyList<TResult>> QueryAsync<TResult>(this BraidDatabase database, string query, CancellationToken cancellationToken)
        => QueryAsync<TResult>(database, query, parameters: null, cancellationToken);

    /// <summary>Executes a text query inside a caller-supplied session and materialises the single result column as typed results.</summary>
    /// <typeparam name="TResult">Result element type.</typeparam>
    /// <param name="session">Read or write session.</param>
    /// <param name="query">Text query.</param>
    /// <param name="parameters">Optional named parameters.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static async ValueTask<IReadOnlyList<TResult>> QueryAsync<TResult>(
        this IReadSession session,
        string query,
        object? parameters = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var result = await QueryAsync(session, query, parameters, cancellationToken).ConfigureAwait(false);
        var textSession = session as ITextSession ?? throw new UnsupportedFeatureException("BRAID-QUERY-100", "This session implementation does not support text queries.");
        return MaterializeTyped<TResult>(result, textSession.Runtime);
    }

    /// <summary>Executes a text query with no parameters.</summary>
    /// <param name="database">Target database.</param>
    /// <param name="query">Text query (v1.0 Cypher-compatible, GQL-aligned subset).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static ValueTask<QueryResult> QueryAsync(this BraidDatabase database, string query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        return QueryAsync(database, query, new QueryExecutionOptions(), cancellationToken);
    }

    /// <summary>Executes a parameterized text query; values are bound through <c>$name</c> parameters.</summary>
    /// <param name="database">Target database.</param>
    /// <param name="query">Text query.</param>
    /// <param name="parameters">An anonymous object, dictionary, or key/value sequence supplying named parameters.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static ValueTask<QueryResult> QueryAsync(this BraidDatabase database, string query, object? parameters, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        return QueryAsync(database, query, new QueryExecutionOptions { Parameters = parameters }, cancellationToken);
    }

    /// <summary>Executes a text query with explicit parameters and resource limits.</summary>
    /// <param name="database">Target database.</param>
    /// <param name="query">Text query.</param>
    /// <param name="options">Parameters, row limits, expansion limits, and timeout.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static ValueTask<QueryResult> QueryAsync(this BraidDatabase database, string query, QueryExecutionOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(query);
        return ExecuteDatabaseAsync(database, query, options, cancellationToken);
    }

    /// <summary>Executes a text query inside a caller-supplied session (reads use its snapshot; writes stage into it without committing).</summary>
    /// <param name="session">Read or write session.</param>
    /// <param name="query">Text query.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static ValueTask<QueryResult> QueryAsync(this IReadSession session, string query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return QueryAsync(session, query, new QueryExecutionOptions(), cancellationToken);
    }

    /// <summary>Executes a parameterized text query inside a caller-supplied session.</summary>
    /// <param name="session">Read or write session.</param>
    /// <param name="query">Text query.</param>
    /// <param name="parameters">An anonymous object, dictionary, or key/value sequence supplying named parameters.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static ValueTask<QueryResult> QueryAsync(this IReadSession session, string query, object? parameters, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return QueryAsync(session, query, new QueryExecutionOptions { Parameters = parameters }, cancellationToken);
    }

    /// <summary>Executes a text query inside a caller-supplied session with explicit parameters and limits.</summary>
    /// <param name="session">Read or write session.</param>
    /// <param name="query">Text query.</param>
    /// <param name="options">Parameters and resource limits.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static ValueTask<QueryResult> QueryAsync(this IReadSession session, string query, QueryExecutionOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(query);
        return ExecuteSessionAsync(session, query, options, cancellationToken);
    }

    /// <summary>Parses, binds, and explains a text query without executing it.</summary>
    /// <param name="database">Target database.</param>
    /// <param name="query">Text query.</param>
    /// <param name="parameters">Optional named parameters.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static ValueTask<ExplainPlan> ExplainQueryAsync(this BraidDatabase database, string query, object? parameters = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        var options = new QueryExecutionOptions { Parameters = parameters };
        return ExplainQueryAsync(database, query, options, cancellationToken);
    }

    /// <summary>Parses, binds, and explains a text query with explicit limits without executing it.</summary>
    /// <param name="database">Target database.</param>
    /// <param name="query">Text query.</param>
    /// <param name="options">Parameters and resource limits.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static ValueTask<ExplainPlan> ExplainQueryAsync(this BraidDatabase database, string query, QueryExecutionOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(query);
        return ExplainDatabaseAsync(database, query, options, cancellationToken);
    }

    private static IReadOnlyList<TResult> MaterializeTyped<TResult>(QueryResult result, ModelRuntime runtime)
    {
        if (typeof(TResult) == typeof(GraphRow)) return result.Rows.Cast<TResult>().ToArray();
        if (result.Columns.Count == 0)
        {
            if (result.RawRows.Count == 0) return [];
            throw new QueryBindException("BRAID-QUERY-140", "Typed QueryAsync<TResult> requires exactly one result column.");
        }

        if (result.Columns.Count != 1)
            throw new QueryBindException("BRAID-QUERY-140", $"Typed QueryAsync<TResult> requires exactly one result column but the query returned {result.Columns.Count}. Use the dynamic GraphRow result or add an explicit single-column RETURN.");
        var column = result.Columns[0];
        var values = new List<TResult>(result.RawRows.Count);
        foreach (var rawRow in result.RawRows)
        {
            var value = rawRow[column];
            if (value.IsNull)
            {
                values.Add(default!);
                continue;
            }

            if (value.Kind == QValueKind.Node && runtime.TryGetNodeType(typeof(TResult), out var nodeType))
            {
                values.Add((TResult)EntityMapping.Hydrate(nodeType.Mapper, value.Node!.Properties, nodeType.Properties));
                continue;
            }

            if (value.Kind == QValueKind.Relationship && runtime.TryGetRelationshipType(typeof(TResult), out var relationshipType))
            {
                values.Add((TResult)EntityMapping.Hydrate(relationshipType.Mapper, value.Relationship!.Properties, relationshipType.Properties));
                continue;
            }

            var publicRow = new GraphRow(result.Columns, new Dictionary<string, object?>(StringComparer.Ordinal) { [column] = TextValues.ToPublic(value, runtime) });
            values.Add(publicRow.Get<TResult>(column));
        }

        return values;
    }

    private static async ValueTask<QueryResult> ExecuteDatabaseAsync(BraidDatabase database, string query, QueryExecutionOptions options, CancellationToken cancellationToken)
    {
        options.Validate();
        var parameters = TextValues.ConvertParameters(options.Parameters);
        var statement = await RunWithTimeoutAsync(options, cancellationToken, token =>
        {
            token.ThrowIfCancellationRequested();
            var parsed = QueryParser.Parse(query, options);
            TextQueryExecutor.Validate(parsed, database.Runtime, options, parameters);
            return new ValueTask<QueryStatement>(parsed);
        }).ConfigureAwait(false);

        if (!statement.IsWrite)
        {
            return await RunWithTimeoutAsync(options, cancellationToken, token =>
            {
                var result = TextQueryExecutor.Execute(statement, database.CurrentSnapshot, database.Runtime, writer: null, options, parameters, token);
                return new ValueTask<QueryResult>(result);
            }).ConfigureAwait(false);
        }

        return await RunWithTimeoutAsync(options, cancellationToken, async token =>
        {
            var session = await database.BeginWriteAsync(token).ConfigureAwait(false);
            try
            {
                var textSession = (ITextSession)session;
                var result = TextQueryExecutor.Execute(statement, textSession.GetQuerySnapshot(), database.Runtime, textSession, options, parameters, token);
                await session.CommitAsync(token).ConfigureAwait(false);
                return result;
            }
            catch
            {
                await session.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            finally
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
    }

    private static async ValueTask<QueryResult> ExecuteSessionAsync(IReadSession session, string query, QueryExecutionOptions options, CancellationToken cancellationToken)
    {
        var textSession = session as ITextSession ?? throw new UnsupportedFeatureException("BRAID-QUERY-100", "This session implementation does not support text queries.");
        options.Validate();
        var parameters = TextValues.ConvertParameters(options.Parameters);
        return await RunWithTimeoutAsync(options, cancellationToken, async token =>
        {
            var statement = QueryParser.Parse(query, options);
            TextQueryExecutor.Validate(statement, textSession.Runtime, options, parameters, textSession);
            try
            {
                var result = TextQueryExecutor.Execute(statement, textSession.GetQuerySnapshot(), textSession.Runtime, statement.IsWrite ? textSession : null, options, parameters, token);
                return result;
            }
            catch
            {
                if (statement.IsWrite && session is IWriteSession writable)
                    await writable.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }).ConfigureAwait(false);
    }

    private static async ValueTask<ExplainPlan> ExplainDatabaseAsync(BraidDatabase database, string query, QueryExecutionOptions options, CancellationToken cancellationToken)
    {
        var parameters = TextValues.ConvertParameters(options.Parameters);
        options.Validate();
        return await RunWithTimeoutAsync(options, cancellationToken, token =>
        {
            token.ThrowIfCancellationRequested();
            var statement = QueryParser.Parse(query, options);
            TextQueryExecutor.Validate(statement, database.Runtime, options, parameters);
            var plan = TextQueryPlanner.Explain(statement, database.CurrentSnapshot, database.Runtime, options, parameters, database.Model?.Fingerprint ?? "none");
            return new ValueTask<ExplainPlan>(plan);
        }).ConfigureAwait(false);
    }

    private static async ValueTask<T> RunWithTimeoutAsync<T>(QueryExecutionOptions options, CancellationToken callerToken, Func<CancellationToken, ValueTask<T>> action)
    {
        if (options.Timeout is null) return await action(callerToken).ConfigureAwait(false);
        var timeout = options.Timeout.Value;
        if (timeout <= TimeSpan.Zero) throw new QueryTimeoutException("BRAID-QUERY-003", $"Query time budget {timeout} has expired.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        linked.CancelAfter(timeout);
        try
        {
            return await action(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            throw new QueryTimeoutException("BRAID-QUERY-003", $"Query exceeded configured time budget {timeout}.");
        }
    }
}

