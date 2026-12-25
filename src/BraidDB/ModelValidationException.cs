namespace BraidDB;

/// <summary>Thrown when a BraidDB graph model is invalid (missing/duplicate keys, unsupported types, bad labels, etc.).</summary>
public sealed class ModelValidationException : BraidException
{
    /// <summary>Initializes a model-validation exception with the stable generic model error code.</summary>
    /// <param name="message">Actionable description of the invalid model configuration.</param>
    public ModelValidationException(string message)
        : base("BRAID-MODEL-001", message)
    {
    }

    /// <summary>Initializes a model-validation exception with an explicit code.</summary>
    /// <param name="code">Stable BraidDB error code.</param>
    /// <param name="message">Actionable description of the invalid model configuration.</param>
    public ModelValidationException(string code, string message)
        : base(code, message)
    {
    }
}
