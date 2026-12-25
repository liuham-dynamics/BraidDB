namespace BraidDB;

/// <summary>
/// Thrown when a lambda/expression cannot be translated to the engine predicate/value AST. The message carries
/// an expression path and supported-form guidance; unsupported expressions are never evaluated client-side.
/// </summary>
public sealed class QueryTranslationException : BraidException
{
    /// <summary>Initializes a query-translation exception with the stable default code.</summary>
    /// <param name="message">Actionable description including the expression path and supported forms.</param>
    public QueryTranslationException(string message)
        : base("BRAID-QUERY-001", message)
    {
    }

    /// <summary>Initializes a query-translation exception with an explicit code.</summary>
    /// <param name="code">Stable BraidDB error code.</param>
    /// <param name="message">Actionable description including the expression path and supported forms.</param>
    public QueryTranslationException(string code, string message)
        : base(code, message)
    {
    }
}

/// <summary>Thrown when a query exceeds configured bounds such as expansion depth, row caps, or arguments.</summary>
public sealed class QueryLimitException : BraidException
{
    /// <summary>Initializes a query-limit exception with the stable default code.</summary>
    /// <param name="message">Actionable description of the limit and how to stay within it.</param>
    public QueryLimitException(string message)
        : base("BRAID-QUERY-002", message)
    {
    }

    /// <summary>Initializes a query-limit exception with an explicit code.</summary>
    /// <param name="code">Stable BraidDB error code.</param>
    /// <param name="message">Actionable description of the limit and how to stay within it.</param>
    public QueryLimitException(string code, string message)
        : base(code, message)
    {
    }
}

/// <summary>Thrown when a query exceeds its configured time budget and is cancelled.</summary>
public sealed class QueryTimeoutException : BraidException
{
    /// <summary>Initializes a query-timeout exception with the stable default code.</summary>
    /// <param name="message">Actionable description of the timeout.</param>
    public QueryTimeoutException(string message)
        : base("BRAID-QUERY-003", message)
    {
    }

    /// <summary>Initializes a query-timeout exception with an explicit code.</summary>
    /// <param name="code">Stable BraidDB error code.</param>
    /// <param name="message">Actionable description of the timeout.</param>
    public QueryTimeoutException(string code, string message)
        : base(code, message)
    {
    }
}
