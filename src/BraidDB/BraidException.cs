namespace BraidDB;

/// <summary>
/// Base exception for BraidDB errors. Derived exceptions carry a stable <see cref="Code"/> and
/// provide a meaningful <see cref="Exception.Message"/>.
/// </summary>
public class BraidException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="BraidException"/> class.</summary>
    /// <param name="code">Stable BraidDB error code.</param>
    /// <param name="message">Human-readable diagnostic message.</param>
    /// <param name="innerException">Optional inner exception.</param>
    public BraidException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        Code = code;
    }

    /// <summary>Gets the stable BraidDB error code.</summary>
    public string Code { get; }
}
