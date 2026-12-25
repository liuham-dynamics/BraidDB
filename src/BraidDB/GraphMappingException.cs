namespace BraidDB;

/// <summary>
/// Thrown when a CLR value cannot be represented as a BraidDB graph value, or a stored graph value cannot be
/// converted back to the declared CLR property type. Messages identify entity/property/category without raw values.
/// </summary>
public sealed class GraphMappingException : BraidException
{
    /// <summary>Initializes a mapping exception with the stable generic mapping error code.</summary>
    /// <param name="message">Actionable description of the mapping failure.</param>
    public GraphMappingException(string message)
        : base("BRAID-MAP-001", message)
    {
    }

    /// <summary>Initializes a mapping exception with an explicit code.</summary>
    /// <param name="code">Stable BraidDB error code.</param>
    /// <param name="message">Actionable description of the mapping failure.</param>
    public GraphMappingException(string code, string message)
        : base(code, message)
    {
    }

    /// <summary>Initializes a mapping exception with an explicit code and inner exception.</summary>
    /// <param name="code">Stable BraidDB error code.</param>
    /// <param name="message">Actionable description of the mapping failure.</param>
    /// <param name="innerException">Optional inner exception.</param>
    public GraphMappingException(string code, string message, Exception? innerException)
        : base(code, message, innerException)
    {
    }
}
